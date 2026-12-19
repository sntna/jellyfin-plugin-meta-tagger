using System.Text.Json;
using System.Runtime.ExceptionServices;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerStateStore
{
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private readonly HashSet<Guid> _activeRuns = [];

    public async Task SaveRunAsync(MetaTaggerRunRecord record, CancellationToken cancellationToken)
    {
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (record.Outcome == "Running") { _activeRuns.Add(record.RunId); }
            else { _activeRuns.Remove(record.RunId); }
            var records = (await ReadHistoryIndexAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var bounded = record.CopyWithoutItems();
            bounded.Summary = record.Summary.CopyForHistory();
            bounded.ItemTypes = [.. record.ItemTypes];
            bounded.RecordedRules = record.RecordedRules is { } rules ? new(rules, rules.Comparer) : null;
            // Reapply bounds for records supplied by a caller or loaded from disk.
            if (JsonSerializer.SerializeToUtf8Bytes(bounded.RecordedRules).Length > MetaTaggerRunRecord.DetailByteLimit)
            {
                bounded.RecordedRules = null;
                bounded.DetailsTruncated = true;
                bounded.DetailsUnavailableReason = "Recorded rules exceeded the detail size limit and were not retained.";
            }
            foreach (var item in record.Items)
            {
                if (!bounded.CanRetainItem()) { break; }
                bounded.AddItem(item);
            }
            ExceptionDispatchInfo? publicationFailure = null;
            try
            {
                await AtomicWriteAsync(RunPath(record.RunId), bounded, false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Retain the attempt and its counts even when its detail file cannot publish.
                // Never let an earlier file for this ID masquerade as the current result.
                bounded.DetailsAvailable = false;
                bounded.DetailsUnavailableReason = "Item details could not be published. Counts describe the recorded attempt; do not repeat writes based on missing history.";
                bounded.Items = [];
                publicationFailure = ExceptionDispatchInfo.Capture(exception);
            }
            records.RemoveAll(run => run.RunId == record.RunId);
            records.Insert(0, bounded.CopyWithoutItems());
            var expired = records.Skip(20).Select(run => run.RunId).ToArray();
            await AtomicWriteAsync(HistoryPath, records.Take(20).ToArray(), false, cancellationToken).ConfigureAwait(false);
            foreach (var id in expired)
            {
                try
                {
                    File.Delete(RunPath(id));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The retained index is already published and no longer names this run, so the
                    // publish succeeded. LoadRunAsync only reads files named in the index, making an
                    // undeletable expired detail a harmless orphan. Never report it as a history
                    // publication failure, and never let it replace a real one.
                }
            }
            publicationFailure?.Throw();
        }
        finally { _historyGate.Release(); }
    }

    public async Task<IReadOnlyList<MetaTaggerRunRecord>> LoadRunsAsync(CancellationToken cancellationToken)
    {
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await ReadHistoryIndexAsync(cancellationToken).ConfigureAwait(false);
            foreach (var record in records) { MarkInterrupted(record); }
            return records;
        }
        finally { _historyGate.Release(); }
    }

    public async Task<MetaTaggerRunRecord?> LoadRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = (await ReadHistoryIndexAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(run => run.RunId == runId);
            if (entry is null) { return null; }
            if (!entry.DetailsAvailable)
            {
                MarkInterrupted(entry);
                return entry;
            }
            try
            {
                var details = await ReadJsonAsync<MetaTaggerRunRecord>(RunPath(runId), cancellationToken).ConfigureAwait(false);
                if (details is null || details.RunId != runId) { throw new JsonException("Run identity mismatch."); }
                if (details.PublicationRevision != entry.PublicationRevision || details.Outcome != entry.Outcome || details.EndedUtc != entry.EndedUtc)
                {
                    throw new JsonException("Run detail publication does not match its retained index.");
                }
                MarkInterrupted(details);
                return details;
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                entry.DetailsAvailable = false;
                entry.DetailsUnavailableReason = "Matching item details are missing, unreadable, or were not fully published. Do not repeat writes based on missing history.";
                entry.Items = [];
                MarkInterrupted(entry);
                return entry;
            }
        }
        finally { _historyGate.Release(); }
    }

    public async Task<MetaTaggerRunRecord?> LoadUnchangedRunAsync(Guid runId, long publicationRevision,
        CancellationToken cancellationToken)
    {
        await _historyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = (await ReadHistoryIndexAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(run => run.RunId == runId);
            // A running entry this process no longer runs now reads as interrupted, which is a change.
            return entry is not null && entry.PublicationRevision == publicationRevision
                && (entry.Outcome != "Running" || _activeRuns.Contains(runId)) ? entry : null;
        }
        finally { _historyGate.Release(); }
    }

    private async Task<IReadOnlyList<MetaTaggerRunRecord>> ReadHistoryIndexAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists(HistoryPath))
            {
                return (await ReadJsonAsync<MetaTaggerRunRecord[]>(HistoryPath, cancellationToken).ConfigureAwait(false) ?? [])
                    .Where(run => run is not null && run.RunId != Guid.Empty).Take(20).ToArray();
            }

            // Preserve a known latest result from versions without run history.
            var summary = await LoadSummaryAsync(cancellationToken).ConfigureAwait(false);
            if (summary is null) { return []; }
            var record = new MetaTaggerRunRecord
            {
                RunId = new Guid(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(summary)).AsSpan(0, 16)),
                Operation = summary.RunMode == "ClearGeneratedTags" ? (summary.PreviewOnly ? "Cleanup preview" : "Cleanup apply") : (summary.PreviewOnly ? "Preview" : "Apply"), Invocation = "Legacy summary",
                Scope = "Scope unavailable in legacy summary",
                ConfigurationRevision = summary.ConfigurationRevision, StartedUtc = summary.LastRunUtc ?? DateTimeOffset.MinValue,
                Outcome = "Legacy summary", Summary = summary
            };
            var changes = await LoadPreviewChangesAsync(cancellationToken).ConfigureAwait(false);
            if (summary.PreviewOnly && changes.Count == summary.PreviewChangesExported
                && summary.PreviewChangesChecksum == MetaTaggerPreviewChangeChecksum.Compute(changes))
            {
                foreach (var change in changes)
                {
                    if (!record.CanRetainItem()) { break; }
                    record.AddItem(new MetaTaggerRunItem
                    {
                        ItemId = change.ItemId, Name = change.ItemName ?? string.Empty, ItemType = change.ItemType ?? string.Empty,
                        Outcome = "Changes", AddedTags = change.AddedTags, RemovedTags = change.RemovedTags, PreviewRemovedTags = change.PreviewRemovedTags
                    });
                }
                record.DetailsTruncated |= record.Items.Count < summary.ItemsScanned;
            }
            else { record.DetailsAvailable = false; }
            record.Summary.PreviewChangesExportPath = null;
            await AtomicWriteAsync(RunPath(record.RunId), record, false, cancellationToken).ConfigureAwait(false);
            var index = new[] { record.CopyWithoutItems() };
            await AtomicWriteAsync(HistoryPath, index, false, cancellationToken).ConfigureAwait(false);
            return index;
        }
        catch (Exception exception) when (!File.Exists(HistoryPath) && exception is FileNotFoundException)
        {
            return [];
        }
    }

    private void MarkInterrupted(MetaTaggerRunRecord record)
    {
        if (record.Outcome == "Running" && !_activeRuns.Contains(record.RunId))
        {
            record.Outcome = "Interrupted";
            record.Summary.Outcome = "Interrupted";
        }
    }

    private string HistoryPath => Path.Combine(_directory, "run-history.json");
    private string RunPath(Guid id) => Path.Combine(_directory, "runs", id.ToString("N") + ".json");
}
