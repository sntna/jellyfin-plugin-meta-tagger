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
        IMetaTaggerStateStore stateStore,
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
        _itemExecution = new ItemExecution(host, processor, clock, logger, _itemEvaluation);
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

    private async Task<MetaTaggerRunSummary> RunCoordinatedAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken,
        RunRequest request,
        List<MetaTaggerPreviewChange>? capturedChanges = null,
        List<string>? missingRecordedTags = null,
        MetaTaggerRunSummary? summary = null)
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

        summary ??= new MetaTaggerRunSummary();
        summary.ConfigurationRevision = configuration.ConfigurationRevision;
        summary.LastRunUtc = started;
        summary.Invocation = request.Invocation;
        summary.RunMode = request.ClearGeneratedTags ? "ClearGeneratedTags" : requested.Mode.ToString();
        summary.PreviewOnly = requested.PreviewOnly;
        if (!request.ClearGeneratedTags) { GenerationPolicy.DescribeGenerationState(summary, configuration.Installation); }

        var record = CreateRunRecord(summary,
            request.ClearGeneratedTags ? (requested.PreviewOnly ? "Cleanup preview" : "Cleanup apply") : (requested.PreviewOnly ? "Preview" : "Apply"),
            request.CleanupItemId?.ToString("N") ?? (request.ClearGeneratedTags ? "Entire library" : "Configured item types across all libraries"),
            summary.Invocation, includedItemTypes.Select(type => type.ToString()).ToArray(), configuration, requested.Rules);
        MetaTaggerStateStore.LedgerCycle? activeCycle = null;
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

            var cycle = await _stateStore.BeginCycleAsync(requested.NeedsWriteProbe, cancellationToken).ConfigureAwait(false);
            if (cycle.Error is { } error)
            {
                _logger.LogError(error, "Meta Tagger could not prepare its tracking ledger. Falling back to Preview.");
            }
            var state = cycle.Records;
            var plan = requested.Resolve(cycle.Access);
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
            var generationSnapshot = await generation.StartAsync(
                () => cycle.StartLibraryAsync(runProfileKey, scopedItemIds,
                    generation.RestartCycle || options.ApprovedCleanupChanges is not null, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            activeCycle = cycle;
            var itemContext = new LibraryItemContext(configuration, cycle, plan, generationSnapshot, budget, started, summary);
            NoteTagsPassedByVersion020(itemContext, itemsById);
            await ProcessLibraryItemsAsync(itemContext, itemsById, record, previewChanges, missingRecordedTags,
                progress, cancellationToken).ConfigureAwait(false);
            var claimWaits = false;
            if (summary.ItemsRemaining == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                claimWaits = plan.Actions.HasFlag(MetaTaggerOneTimeAction.Claim)
                    && ClaimWaits(itemContext, itemsById, record, cancellationToken);
                if (ShouldPruneLedger(options))
                {
                    summary.LedgerEntriesPruned = state.PruneMissingItems(
                        scopedItemIds,
                        includedItemTypes.Select(itemType => itemType.ToString()));
                }
            }

            if (options.PreviewOnly && previewChanges.Count > 0)
            {
                summary.PreviewChangesChecksum = MetaTaggerPreviewChangeChecksum.Compute(previewChanges);
                summary.PreviewChangesExportPath = await _stateStore
                    .SavePreviewChangesAsync(previewChanges, cancellationToken)
                    .ConfigureAwait(false);
                summary.PreviewChangesExported = previewChanges.Count;
            }

            // A consumed cleanup approval cannot resume without another preview.
            await cycle.FinishAsync(options.ApprovedCleanupChanges is not null, cancellationToken,
                keepOpen: summary.BudgetLimitReached).ConfigureAwait(false);
            stopwatch.Stop();
            summary.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;

            CompleteOutcome(summary);
            await _stateStore.SaveSummaryAsync(summary, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            capturedChanges?.AddRange(previewChanges);
            var acknowledgedActions = summary.ItemsRemaining == 0 && !summary.BudgetLimitReached
                ? plan.Actions
                : MetaTaggerOneTimeAction.None;
            if (claimWaits) { acknowledgedActions &= ~MetaTaggerOneTimeAction.Claim; }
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
            if (activeCycle is not null) { summary.ItemsRemaining = activeCycle.Remaining; }
            await PublishHistoryAsync(record, finished: true).ConfigureAwait(false);
        }
    }

    private async Task ProcessLibraryItemsAsync(LibraryItemContext itemContext,
        Dictionary<string, BaseItem> itemsById, MetaTaggerRunRecord record, List<MetaTaggerPreviewChange> previewChanges,
        List<string>? missingRecordedTags, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cycle = itemContext.Cycle;
        var budget = itemContext.Budget;
        var summary = itemContext.Summary;
        var cycleSize = cycle.Remaining;
        summary.ItemsRemaining = cycleSize;
        var historyPublished = _clock.UtcNow;
        while (cycle.Current is { } itemId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.ShouldStopBeforeItem(summary, _clock.UtcNow, out var budgetReason))
            {
                MetaTaggerRunBudget.MarkBudgetLimitReached(summary, budgetReason, cycle.Remaining);
                break;
            }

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
                summary.ItemsRemaining = cycle.Remaining;
                historyPublished = await PublishHistoryProgressAsync(record, historyPublished).ConfigureAwait(false);
                if (cycleSize > 0)
                {
                    progress.Report((cycleSize - cycle.Remaining) * 100d / cycleSize);
                }
            }
        }

        summary.ItemsRemaining = cycle.Remaining;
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

    // Every library run can resume a cycle that Next scheduled run started, so both note the tags.
    private static void NoteWaitingTags(LibraryItemContext context, BaseItem item)
    {
        var itemId = item.Id.ToString("N");
        var entry = context.Cycle.Records.Items.GetValueOrDefault(itemId);
        if (context.Plan.Rules.ClaimLegacy
            && context.Eligibility?.Decide(item, entry) is not (null or GenerationItemEligibility.Eligible)
            && UnrecordedTags(item.Tags, entry, context.Plan.Rules.Format) is { Length: > 0 } tags)
        {
            context.Cycle.NoteWaitingTags(itemId, tags);
        }
    }

    // Version 0.2.0 did not save which tags wait. A person may have entered an unrecorded tag after the plugin recorded
    // the item, so a tag waits only on an item without any record: the cycle certainly skipped that one.
    private static void NoteTagsPassedByVersion020(LibraryItemContext context, Dictionary<string, BaseItem> itemsById)
    {
        if (!context.Plan.Rules.ClaimLegacy || context.Eligibility is not { } eligibility) { return; }
        foreach (var itemId in context.Cycle.TakeItemsPassedByVersion020(itemsById.Keys))
        {
            var item = itemsById[itemId];
            var entry = context.Cycle.Records.Items.GetValueOrDefault(itemId);
            var tags = UnrecordedTags(item.Tags, entry, context.Plan.Rules.Format);
            if (tags.Length == 0) { continue; }
            var skipped = entry is null && eligibility.Decide(item, entry) == GenerationItemEligibility.BackfillRequired;
            context.Cycle.NoteWaitingTags(itemId, skipped ? tags : []);
        }
    }

    // A tag the cycle passed stops waiting once it is recorded, removed or protected. A person can change the item
    // after the run listed or passed it, so only the item as it is now decides.
    private bool ClaimWaits(LibraryItemContext context, Dictionary<string, BaseItem> itemsById, MetaTaggerRunRecord record,
        CancellationToken cancellationToken)
    {
        var format = context.Plan.Rules.Format;
        var unverified = false;
        foreach (var (itemId, noted) in context.Cycle.WaitingTags)
        {
            var certain = noted.Length > 0;
            // One uncertain tag is enough for the instruction.
            if ((unverified && !certain) || !itemsById.TryGetValue(itemId, out var listed)) { continue; }
            var entry = context.Cycle.Records.Items.GetValueOrDefault(itemId);
            if (certain && !noted.Except(entry?.LastAppliedTags ?? [], StringComparer.OrdinalIgnoreCase).Any()) { continue; }

            cancellationToken.ThrowIfCancellationRequested();
            // The cycle already used its item allowance. Only elapsed time applies here.
            if (context.Budget.ShouldStopBeforeItem(new MetaTaggerRunSummary(), _clock.UtcNow, out var reason))
            {
                // The cycle stays open, so the next run finishes this check without repeating the items.
                MetaTaggerRunBudget.MarkBudgetLimitReached(context.Summary, reason, 0);
                return true;
            }

            try
            {
                if (_host.GetItem(listed.Id) is not { } item || IsMetadataLocked(item) || HasSkipControl(item, format)) { continue; }
                var tags = UnrecordedTags(item.Tags, entry, format);
                if (tags.Intersect(noted, StringComparer.OrdinalIgnoreCase).Any()) { return true; }
                unverified |= !certain && tags.Length > 0;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Summary.Failures++;
                _logger.LogError(exception, "Meta Tagger could not check the waiting tags of item {ItemId}.", listed.Id);
                record.AddItem(new MetaTaggerRunItem
                {
                    ItemId = itemId, Name = listed.Name, ItemType = listed.GetType().Name, Outcome = "Failed",
                    WriteOutcome = "NotAttempted", OwnershipOutcome = "NotApplicable", KeptTags = [.. listed.Tags ?? []],
                    Reason = "Jellyfin could not read this item to check its waiting tags. Check the server log."
                        + (certain ? " Next scheduled run stays on." : string.Empty)
                });
                if (certain) { return true; }
                unverified = true;
            }
        }

        context.Summary.EarlierTagsUnverified = unverified;
        return false;
    }

    private static string[] UnrecordedTags(IEnumerable<string>? tags, MetaTaggerStateItem? entry, TagFormat format)
        => (tags ?? []).Where(tag => format.IsGenerated(tag) && !format.IsManual(tag))
            .Except(entry?.LastAppliedTags ?? [], StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool IsMetadataLocked(BaseItem item)
        => item.IsLocked || item.LockedFields?.Contains(MetadataField.Tags) == true;

    private static bool HasSkipControl(BaseItem item, TagFormat format)
        => (item.Tags ?? []).Any(tag => string.Equals(tag, format.Skip, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, format.Lock, StringComparison.OrdinalIgnoreCase));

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
