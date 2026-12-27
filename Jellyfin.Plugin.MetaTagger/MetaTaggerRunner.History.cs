using System.Text.Json;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerRunner
{
    internal async Task RecordPostScanCooldownSkipAsync(CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var configuration = _host.GetConfiguration();
            var summary = new MetaTaggerRunSummary
            {
                LastRunUtc = _clock.UtcNow, Invocation = "PostScan", PreviewOnly = configuration.PreviewOnly,
                ConfigurationRevision = configuration.ConfigurationRevision
            };
            var record = CreateRunRecord(summary, "Automatic run", "Configured item types across all libraries", "PostScan", configuration: configuration);
            summary.Outcome = "Skipped: cooldown";
            // A skipped trigger is history, not a tagging run. Keep the last-run timestamp
            // and preview export intact so repeated scans cannot extend the cooldown.
            await PublishHistoryAsync(record, finished: true).ConfigureAwait(false);
        }
        finally { _runGate.Release(); }
    }

    private MetaTaggerRunRecord CreateRunRecord(MetaTaggerRunSummary summary, string operation, string scope,
        string invocation = "Dashboard", string[]? itemTypes = null, PluginConfiguration? configuration = null,
        TagRules? rules = null)
    {
        summary.Outcome = "Running";
        summary.Invocation = invocation;
        configuration ??= CloneConfiguration(_host.GetConfiguration());
        return new MetaTaggerRunRecord
        {
            RunId = summary.RunId, Operation = operation, Scope = scope, Invocation = invocation,
            ConfigurationRevision = summary.ConfigurationRevision, StartedUtc = summary.LastRunUtc ?? _clock.UtcNow,
            Summary = summary, DetailVersion = 1, RecordedRules = MetaTaggerRecordedRules.Capture(configuration, rules),
            ItemTypes = itemTypes ?? GetIncludedItemTypes(configuration).Select(type => type.ToString()).ToArray()
        };
    }

    private async Task PublishHistoryAsync(MetaTaggerRunRecord record, bool finished = false)
    {
        if (finished)
        {
            CompleteOutcome(record.Summary);
            record.Outcome = record.Summary.Outcome;
            record.EndedUtc = _clock.UtcNow;
        }

        record.PublicationRevision++;
        try
        {
            await _stateStore.SaveRunAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // History is display data; the ownership checkpoint remains authoritative.
            _logger.LogError(exception, "Meta Tagger run history could not be published for {RunId}. Do not repeat writes based on missing history.", record.RunId);
        }
    }

    // Each publication rewrites and flushes the run's detail file and the history index.
    // Library progress publishes on this interval; the start and finish always publish.
    private static readonly TimeSpan HistoryProgressInterval = TimeSpan.FromSeconds(2);

    private async Task<DateTimeOffset> PublishHistoryProgressAsync(MetaTaggerRunRecord record, DateTimeOffset lastPublished,
        bool force = false)
    {
        var now = _clock.UtcNow;
        if (!force && now - lastPublished < HistoryProgressInterval) { return lastPublished; }
        await PublishHistoryAsync(record).ConfigureAwait(false);
        return now;
    }

    // Version 0.2.0 did not save which tags wait. A person may have entered an unrecorded tag after the cycle recorded
    // the item, so a tag waits only when the records or the run history show that the cycle skipped its item.
    private async Task NoteTagsPassedByVersion020Async(LibraryItemContext context, Dictionary<string, BaseItem> itemsById,
        CancellationToken cancellationToken)
    {
        if (!context.Plan.Rules.ClaimLegacy || context.Eligibility is not { } eligibility) { return; }
        var format = context.Plan.Rules.Format;
        var unproven = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var itemId in context.Cycle.TakeItemsPassedByVersion020(itemsById.Keys))
        {
            var item = itemsById[itemId];
            var entry = context.Cycle.Records.Items.GetValueOrDefault(itemId);
            var tags = UnrecordedTags(item.Tags, entry, format);
            if (tags.Length == 0) { continue; }
            // Removing the last recorded tag also makes an item need backfill, but that leaves a confirmed write.
            if (entry?.LastWriteUtc is null && eligibility.Decide(item, entry) == GenerationItemEligibility.BackfillRequired)
            {
                context.Cycle.NoteWaitingTags(itemId, tags);
            }
            else { unproven.Add(itemId); }
        }

        if (unproven.Count == 0) { return; }
        // The latest run that could record earlier tags on an item shows whether it did, and which tags the item had.
        foreach (var listed in (await LoadRunHistoryAsync(cancellationToken).ConfigureAwait(false))
            .Where(run => run.Scope == MetaTaggerRunSummaryFormatter.LibraryScope && MetaTaggerRecordedRules.ClaimedExistingTags(run)))
        {
            var run = await _stateStore.LoadRunAsync(listed.RunId, cancellationToken).ConfigureAwait(false);
            foreach (var row in run?.Items ?? [])
            {
                // A run that could not read the item shows nothing about its tags.
                if ((row.GenerationEligibility is null && row.Outcome == "Failed") || !unproven.Remove(row.ItemId)) { continue; }
                if (row.GenerationEligibility is null or nameof(GenerationItemEligibility.Eligible)) { continue; }
                var tags = UnrecordedTags(row.KeptTags.Concat(row.RemovedTags),
                    context.Cycle.Records.Items.GetValueOrDefault(row.ItemId), format);
                if (tags.Length > 0) { context.Cycle.NoteWaitingTags(row.ItemId, tags); }
            }

            // This run may have passed an item that its details do not list, so an older run proves nothing.
            if (run is not { DetailsAvailable: true, DetailsTruncated: false } || run.Outcome == "Interrupted") { break; }
        }

        foreach (var itemId in unproven) { context.Cycle.NoteWaitingTags(itemId, []); }
    }

    private async Task<IReadOnlyList<MetaTaggerRunRecord>> LoadRunHistoryAsync(CancellationToken cancellationToken)
    {
        try { return await _stateStore.LoadRunsAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "Meta Tagger could not read its run history to find tags that wait for backfill.");
            return [];
        }
    }

    private static void CompleteOutcome(MetaTaggerRunSummary summary)
    {
        if (summary.Outcome == "Running")
        {
            summary.Outcome = summary.BudgetLimitReached ? "Budget limited" : summary.Failures > 0 ? "Partial failure" : "Completed";
        }
    }
}
