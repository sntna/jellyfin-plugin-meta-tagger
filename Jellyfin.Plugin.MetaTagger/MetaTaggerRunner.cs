using System.Diagnostics;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerRunner
{
    private readonly IMetaTaggerHost _host;
    private readonly GenerationPolicy _generation;
    private readonly ItemEvaluation _itemEvaluation;
    private readonly ItemExecution _itemExecution;
    private readonly IMetaTaggerStateStore _stateStore;
    private readonly ILogger<MetaTaggerRunner> _logger;
    private readonly IMetaTaggerClock _clock;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    // Dashboard checks report a busy runner instead of queueing behind a library run.
    internal const string RunInProgressOutcome = "Run in progress";
    private MetaTaggerCleanupPreview? _pendingCleanup;

    public MetaTaggerRunner(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        MetadataProjectionService metadataProjectionService,
        MetadataTagProcessor processor,
        MetaTaggerStateStore stateStore,
        ILogger<MetaTaggerRunner> logger,
        IMetaTaggerClock clock)
        : this(
            new JellyfinMetaTaggerHost(libraryManager, mediaSourceManager),
            metadataProjectionService,
            processor,
            stateStore,
            logger,
            clock)
    {
    }

    internal MetaTaggerRunner(
        IMetaTaggerHost host,
        MetadataProjectionService metadataProjectionService,
        MetadataTagProcessor processor,
        IMetaTaggerStateStore stateStore,
        ILogger<MetaTaggerRunner> logger,
        IMetaTaggerClock clock)
    {
        _host = host;
        _generation = new GenerationPolicy(stateStore, host.SaveGenerationState, () => host.GetItems(SupportedGenerationTypes), clock);
        _itemEvaluation = new ItemEvaluation(host, metadataProjectionService, processor, stateStore, logger, clock);
        _itemExecution = new ItemExecution(host, processor, stateStore, clock, logger, _itemEvaluation);
        _stateStore = stateStore;
        _logger = logger;
        _clock = clock;
    }

    public IReadOnlyCollection<MetaTaggerCleanupItem> SearchCleanupItems(string searchTerm)
    {
        var term = searchTerm?.Trim() ?? string.Empty;
        if (term.Length < 2 || term.Length > 200)
        {
            return [];
        }

        if (Guid.TryParseExact(term, "N", out var id) || Guid.TryParseExact(term, "D", out id))
        {
            var item = _host.GetItem(id);
            if (item is null || !SupportedGenerationTypes.Any(type => type.ToString() == item.GetType().Name))
            {
                return [];
            }

            return [new MetaTaggerCleanupItem
            {
                ItemId = item.Id, Name = item.Name, ItemType = item.GetType().Name, Path = item.Path
            }];
        }

        const int limit = 50;
        return _host.BrowseItems(term, null, 0, limit).Items
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ItemId)
            .Take(limit)
            .Select(item => new MetaTaggerCleanupItem
            {
                ItemId = item.ItemId,
                Name = item.Name,
                ItemType = item.ItemType,
                Path = item.Path
            })
            .ToArray();
    }

    public async Task<MetaTaggerCleanupPreview> PreviewCleanupAsync(
        Guid? itemId,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new MetaTaggerCleanupPreview { ItemId = itemId, Summary = RunInProgressSummary(previewOnly: true) };
        }
        try
        {
            _pendingCleanup = null;
            var changes = new List<MetaTaggerPreviewChange>();
            var missingRecordedTags = new List<string>();
            var summary = await RunCoordinatedAsync(
                progress,
                cancellationToken,
                RunRequest.Removal(itemId),
                changes, missingRecordedTags).ConfigureAwait(false);
            var preview = new MetaTaggerCleanupPreview
            {
                Token = changes.Count > 0 ? Guid.NewGuid().ToString("N") : null,
                ItemId = itemId,
                Summary = summary,
                Changes = changes.ToArray(),
                MissingRecordedTags = missingRecordedTags.ToArray()
            };
            _pendingCleanup = preview;
            return preview;
        }
        finally
        {
            _runGate.Release();
        }
    }

    public async Task<MetaTaggerRunSummary> ApplyCleanupAsync(
        string token,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        // The reviewed preview stays valid; nothing was removed while another run held the gate.
        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) { return RunInProgressSummary(previewOnly: false); }
        try
        {
            var preview = _pendingCleanup;
            if (string.IsNullOrWhiteSpace(token)
                || preview?.Token != token
                || preview.Summary.ConfigurationRevision != _host.GetConfiguration().ConfigurationRevision)
            {
                throw new InvalidOperationException("The tag removal preview expired or settings changed. Preview tag removal again.");
            }

            _pendingCleanup = null;
            return await RunCoordinatedAsync(
                progress,
                cancellationToken,
                RunRequest.Removal(preview.ItemId, preview.Changes)).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private MetaTaggerRunSummary RunInProgressSummary(bool previewOnly) => new()
    {
        LastRunUtc = _clock.UtcNow, PreviewOnly = previewOnly, RunMode = "ClearGeneratedTags", Outcome = RunInProgressOutcome
    };

    internal (bool RunAfterLibraryScan, int MinimumMinutesBetweenAutoRuns) GetPostScanSettings()
    {
        var configuration = _host.GetConfiguration();
        return (configuration.RunAfterLibraryScan, Math.Max(0, configuration.MinimumMinutesBetweenAutoRuns));
    }

    internal async Task<MetaTaggerRunSummary> RunLibraryAsync(
        RunRequest request, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (request.SingleItem || request.ClearGeneratedTags)
        {
            throw new ArgumentException("Use the item or tag removal entry point.", nameof(request));
        }
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _pendingCleanup = null;
            return await RunCoordinatedAsync(progress, cancellationToken, request).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<MetaTaggerRunSummary> RunCoordinatedAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken,
        RunRequest request,
        List<MetaTaggerPreviewChange>? capturedChanges = null,
        List<string>? missingRecordedTags = null)
    {
        var started = _clock.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var sourceConfiguration = _host.GetConfiguration();
        var requested = request.Bind(sourceConfiguration);
        foreach (var error in requested.Validation.Errors)
        {
            _logger.LogWarning("Meta Tagger configuration issue: {ConfigurationIssue}", error);
        }

        var configuration = requested.Configuration;
        var includedItemTypes = requested.IncludedItemTypes;
        var budget = new MetaTaggerRunBudget(configuration, started);
        var previewChanges = new List<MetaTaggerPreviewChange>();

        var summary = new MetaTaggerRunSummary
        {
            ConfigurationRevision = configuration.ConfigurationRevision,
            LastRunUtc = started,
            Invocation = request.Invocation,
            RunMode = request.ClearGeneratedTags ? "ClearGeneratedTags" : requested.Mode.ToString(),
            PreviewOnly = requested.PreviewOnly
        };
        if (!request.ClearGeneratedTags) { GenerationPolicy.DescribeGenerationState(summary, configuration.Installation); }

        var record = CreateRunRecord(summary,
            request.ClearGeneratedTags ? (requested.PreviewOnly ? "Cleanup preview" : "Cleanup apply") : (requested.PreviewOnly ? "Preview" : "Apply"),
            request.CleanupItemId?.ToString("N") ?? (request.ClearGeneratedTags ? "Entire library" : "Configured item types across all libraries"),
            summary.Invocation, includedItemTypes.Select(type => type.ToString()).ToArray(), configuration, requested.Rules);
        MetaTaggerRunCursor? activeCursor = null;
        await PublishHistoryAsync(record).ConfigureAwait(false);
        try
        {
            if (!configuration.IsEnabled && !request.ClearGeneratedTags)
            {
                summary.Outcome = "Disabled";
                _logger.LogInformation("Meta Tagger is disabled; skipping run.");
                return summary;
            }

            if (includedItemTypes.Length == 0 && !request.ClearGeneratedTags)
            {
                summary.Outcome = "No item types selected";
                _logger.LogInformation("Meta Tagger has no enabled item types; skipping run.");
                return summary;
            }

            var (state, ledger) = await PrepareLedgerAsync(requested, cancellationToken).ConfigureAwait(false);
            var plan = requested.Resolve(ledger);
            var options = plan.Options;
            summary.PreviewOnly = options.PreviewOnly;
            if (plan.PreviewFallback) { summary.Outcome = "Preview fallback"; }

            var generation = await _generation.PrepareLibraryAsync(configuration, options,
                plan.GrantsBackfill, plan.Source, budget, summary, cancellationToken).ConfigureAwait(false);
            if (generation is null) { return summary; }

            // Limit the Jellyfin query without changing the saved cleanup cursor's profile.
            var items = _host.GetItems(options.ClearGeneratedTags ? SupportedGenerationTypes : includedItemTypes);
            var scopedItems = options.CleanupItemId is { } cleanupItemId
                ? items.Where(item => item.Id == cleanupItemId)
                : items;
            if (options.ClearGeneratedTags)
            {
                scopedItems = scopedItems.Where(item => state.Items.TryGetValue(item.Id.ToString("N"), out var entry)
                    && entry?.LastAppliedTags?.Length > 0);
            }

            if (options.ApprovedCleanupChanges is { } approved)
            {
                scopedItems = scopedItems.Where(item => approved.ContainsKey(item.Id.ToString("N")));
            }

            var itemsById = ItemsById(scopedItems);
            var scopedItemIds = itemsById.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var runProfileKey = plan.ProfileKey(generation);
            var cursorChanged = false;
            if (options.ApprovedCleanupChanges is not null)
            {
                // A fresh approval covers its entire preview, even after an earlier cleanup stopped.
                state.RunCursors.Remove(runProfileKey);
            }

            // A retry must capture the current library if an earlier attempt saved a cursor
            // but failed before publishing its new authorization.
            if (generation.RestartCycle || !state.RunCursors.TryGetValue(runProfileKey, out var cursor))
            {
                cursor = new MetaTaggerRunCursor
                {
                    PendingItemIds = itemsById.Keys
                        .Order(StringComparer.Ordinal)
                        .ToArray()
                };
                state.RunCursors[runProfileKey] = cursor;
                cursorChanged = ledger != LedgerAccess.Unreadable;
            }
            else if (cursor!.PendingItemIds.Skip(cursor.NextIndex).Any(id => !scopedItemIds.Contains(id)))
            {
                cursor.PendingItemIds = cursor.PendingItemIds.Skip(cursor.NextIndex).Where(scopedItemIds.Contains).ToArray();
                cursor.NextIndex = 0;
                cursorChanged = ledger != LedgerAccess.Unreadable && !options.PreviewOnly;
            }

            var generationSnapshot = await generation.StartAsync(cursorChanged,
                () => _stateStore.SaveAsync(state, cancellationToken), cancellationToken).ConfigureAwait(false);
            activeCursor = cursor;
            var itemContext = new LibraryItemContext(configuration, state, cursor, runProfileKey, [], plan, generationSnapshot, budget, started, summary);
            await ProcessLibraryItemsAsync(itemContext, itemsById, record, previewChanges, missingRecordedTags,
                progress, cancellationToken).ConfigureAwait(false);
            if (summary.ItemsRemaining == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ShouldPruneLedger(options))
                {
                    summary.LedgerEntriesPruned = state.PruneMissingItems(
                        scopedItemIds,
                        includedItemTypes.Select(itemType => itemType.ToString()));
                }

                state.RunCursors.Remove(runProfileKey);
            }

            if (options.ApprovedCleanupChanges is not null)
            {
                // The consumed approval cannot resume. Remaining work needs another preview.
                state.RunCursors.Remove(runProfileKey);
            }

            if (options.PreviewOnly && previewChanges.Count > 0)
            {
                summary.PreviewChangesChecksum = MetaTaggerPreviewChangeChecksum.Compute(previewChanges);
                summary.PreviewChangesExportPath = await _stateStore
                    .SavePreviewChangesAsync(previewChanges, cancellationToken)
                    .ConfigureAwait(false);
                summary.PreviewChangesExported = previewChanges.Count;
            }

            if (ledger != LedgerAccess.Unreadable) { await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false); }
            stopwatch.Stop();
            summary.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;

            CompleteOutcome(summary);
            await _stateStore.SaveSummaryAsync(summary, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            capturedChanges?.AddRange(previewChanges);
            var acknowledgedActions = summary.ItemsRemaining == 0 && !summary.BudgetLimitReached
                ? plan.Actions
                : MetaTaggerOneTimeAction.None;
            _host.PublishRunConfiguration(new MetaTaggerRunConfigurationPublication(
                sourceConfiguration,
                MetaTaggerRunSummaryFormatter.Format(summary),
                acknowledgedActions));

            _logger.LogInformation(
                "Meta Tagger completed: run {RunMode}, scanned {ItemsScanned}, skipped unchanged {ItemsSkippedUnchanged}, skipped manual {ItemsSkippedManual}, skipped locked {ItemsSkippedLocked}, changed {ItemsChanged}, added {TagsAdded}, removed {TagsRemoved}, writes {WritesApplied}, estimated writes {EstimatedWrites}, previewed stale removals {StaleTagsPreviewed}, legacy kept {LegacyTagsKept}, legacy claimed {LegacyTagsClaimed}, pruned ledger entries {LedgerEntriesPruned}, failures {Failures}, budget reached {BudgetLimitReached}, budget reason {BudgetLimitReason}, preview only {PreviewOnly}, elapsed {ElapsedMilliseconds} ms.",
                summary.RunMode,
                summary.ItemsScanned,
                summary.ItemsSkippedUnchanged,
                summary.ItemsSkippedManual,
                summary.ItemsSkippedLocked,
                summary.ItemsChanged,
                summary.TagsAdded,
                summary.TagsRemoved,
                summary.WritesApplied,
                summary.EstimatedWrites,
                summary.StaleTagsPreviewed,
                summary.LegacyTagsKept,
                summary.LegacyTagsClaimed,
                summary.LedgerEntriesPruned,
                summary.Failures,
                summary.BudgetLimitReached,
                summary.BudgetLimitReason,
                summary.PreviewOnly,
                summary.ElapsedMilliseconds);

            return summary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (summary.Outcome != "Uncertain") { summary.Outcome = "Cancelled"; }
            throw;
        }
        catch
        {
            if (summary.Outcome != "Uncertain") { summary.Outcome = "Failed"; }
            record.FailureReason = "The run did not complete. Inspect item outcomes and the Jellyfin server log before retrying.";
            throw;
        }
        finally
        {
            stopwatch.Stop();
            summary.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
            if (activeCursor is not null) { summary.ItemsRemaining = ItemsRemaining(activeCursor); }
            await PublishHistoryAsync(record, finished: true).ConfigureAwait(false);
        }
    }

    private async Task ProcessLibraryItemsAsync(LibraryItemContext itemContext,
        Dictionary<string, BaseItem> itemsById, MetaTaggerRunRecord record, List<MetaTaggerPreviewChange> previewChanges,
        List<string>? missingRecordedTags, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cursor = itemContext.Cursor;
        var budget = itemContext.Budget;
        var summary = itemContext.Summary;
        var startingIndex = cursor.NextIndex;
        var cycleSize = ItemsRemaining(cursor);
        summary.ItemsRemaining = cycleSize;
        var historyPublished = _clock.UtcNow;
        while (cursor.NextIndex < cursor.PendingItemIds.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.ShouldStopBeforeItem(summary, _clock.UtcNow, out var budgetReason))
            {
                MetaTaggerRunBudget.MarkBudgetLimitReached(summary, budgetReason, ItemsRemaining(cursor));
                break;
            }

            var itemId = cursor.PendingItemIds[cursor.NextIndex];
            var item = itemsById[itemId];
            summary.ItemsScanned++;
            try
            {
                var result = await _itemExecution.ExecuteAsync(
                    new ItemWork.LibraryItem(item, itemContext, missingRecordedTags, record.CanRetainItem()),
                    cancellationToken).ConfigureAwait(false);
                if (result.Detail is { } detail) { record.AddItem(detail); }
                if (result.PreviewChange is not null) { previewChanges.Add(result.PreviewChange); }
                if (result.Status == ItemExecutionStatus.Deferred) { break; }
                if (result.Status is ItemExecutionStatus.Uncertain or ItemExecutionStatus.Cancelled) { result.Error!.Throw(); }
                if (result.WriteDelay is { } delay)
                {
                    // Show the write before a configured pause.
                    historyPublished = await PublishHistoryProgressAsync(record, historyPublished, force: delay > TimeSpan.Zero)
                        .ConfigureAwait(false);
                    await _clock.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                summary.ItemsRemaining = ItemsRemaining(cursor);
                historyPublished = await PublishHistoryProgressAsync(record, historyPublished).ConfigureAwait(false);
                if (cycleSize > 0)
                {
                    progress.Report((cursor.NextIndex - startingIndex) * 100d / cycleSize);
                }
            }
        }

        summary.ItemsRemaining = ItemsRemaining(cursor);
    }

    private static Dictionary<string, BaseItem> ItemsById(IEnumerable<BaseItem> items)
    {
        var itemsById = new Dictionary<string, BaseItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            itemsById.TryAdd(item.Id.ToString("N"), item);
        }

        return itemsById;
    }

    private static void AdvanceCursor(MetaTaggerRunCursor cursor, string itemId)
    {
        if (cursor.NextIndex >= cursor.PendingItemIds.Length
            || !string.Equals(
                cursor.PendingItemIds[cursor.NextIndex],
                itemId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The run cursor can advance only its current pending item.");
        }

        cursor.NextIndex++;
    }

    private static int ItemsRemaining(MetaTaggerRunCursor cursor)
    {
        return Math.Max(0, cursor.PendingItemIds.Length - cursor.NextIndex);
    }

    private static void AddCounts(MetaTaggerRunSummary summary, TagMergeResult merge, TagFormat format)
    {
        summary.TagsAdded += merge.AddedTags.Count;
        summary.TagsRemoved += merge.RemovedTags.Count;
        summary.StaleTagsPreviewed += merge.PreviewRemovedTags.Count;
        summary.LegacyTagsKept += merge.LegacyTagsKept.Count;
        summary.LegacyTagsClaimed += merge.LegacyTagsClaimed.Count;

        foreach (var tag in merge.AddedTags)
        {
            var source = format.TryGetGeneratedSource(tag);
            if (source is null)
            {
                continue;
            }

            summary.TagsAddedBySource[source] = summary.TagsAddedBySource.TryGetValue(source, out var count)
                ? count + 1
                : 1;
        }
    }

    private async Task<(MetaTaggerState State, LedgerAccess Access)> PrepareLedgerAsync(
        BoundRun requested, CancellationToken cancellationToken)
    {
        MetaTaggerState state;
        try
        {
            state = await _stateStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Meta Tagger could not read its tracking ledger; forcing preview-safe cleanup.");
            return (new MetaTaggerState(), LedgerAccess.Unreadable);
        }

        if (requested.NeedsWriteProbe)
        {
            try
            {
                await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Meta Tagger could not write its tracking ledger; forcing preview-only cleanup.");
                return (state, LedgerAccess.WriteFailed);
            }
        }

        return (state, LedgerAccess.Available);
    }

    private static bool ShouldPruneLedger(MetaTaggerRunOptions options)
    {
        return !options.ClearGeneratedTags
            && options.RunMode is MetadataTagRunMode.FullScan or MetadataTagRunMode.RebuildTrackingLedger;
    }

    private static MetaTaggerPreviewChange CreatePreviewChange(BaseItem item, TagMergeResult merge, GenerationItemEligibility? eligibility)
    {
        return new MetaTaggerPreviewChange
        {
            ItemId = item.Id.ToString("N"),
            ItemName = item.Name,
            ItemPath = item.Path,
            ItemType = item.GetType().Name,
            GenerationEligibility = eligibility?.ToString(),
            AddedTags = merge.AddedTags,
            RemovedTags = merge.RemovedTags,
            PreviewRemovedTags = merge.PreviewRemovedTags
        };
    }

    private static PluginConfiguration CloneConfiguration(PluginConfiguration configuration)
    {
        return PluginConfigurationValidator.Sanitize(configuration);
    }

    private static BaseItemKind[] GetIncludedItemTypes(PluginConfiguration configuration)
        => GenerationPolicy.GetIncludedItemTypes(configuration);
}
