using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

    public Task<MetaTaggerRunSummary> RunAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken,
        MetaTaggerRunOptions? requestedOptions = null)
    {
        return requestedOptions is null
            ? RunConfiguredDefaultAsync(progress, cancellationToken)
            : RunSerializedAsync(progress, cancellationToken, requestedOptions, RunInvocation.ExplicitOptions);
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
                new MetaTaggerRunOptions { ClearGeneratedTags = true, CleanupItemId = itemId },
                RunInvocation.ExplicitOptions,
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
                new MetaTaggerRunOptions
                {
                    ClearGeneratedTags = true,
                    CleanupItemId = preview.ItemId,
                    PreviewOnly = false,
                    ApprovedCleanupChanges = preview.Changes.ToDictionary(change => change.ItemId, StringComparer.OrdinalIgnoreCase)
                },
                RunInvocation.ExplicitOptions).ConfigureAwait(false);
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

    internal Task<MetaTaggerRunSummary> RunConfiguredDefaultAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        return RunSerializedAsync(progress, cancellationToken, requestedOptions: null, RunInvocation.ConfiguredDefault);
    }

    internal Task<MetaTaggerRunSummary> RunPostScanAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => RunSerializedAsync(progress, cancellationToken, null, RunInvocation.PostScan);

    internal (bool RunAfterLibraryScan, int MinimumMinutesBetweenAutoRuns) GetPostScanSettings()
    {
        var configuration = CloneConfiguration(_host.GetConfiguration());
        return (configuration.RunAfterLibraryScan, configuration.MinimumMinutesBetweenAutoRuns);
    }

    internal Task<MetaTaggerRunSummary> RunDefaultScheduledAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        return RunSerializedAsync(progress, cancellationToken, requestedOptions: null, RunInvocation.DefaultScheduled);
    }

    internal Task<MetaTaggerRunSummary> RunTaskAsync(IProgress<double> progress, CancellationToken cancellationToken,
        MetaTaggerRunOptions options, bool authorizeBackfill)
        => RunSerializedAsync(progress, cancellationToken, options,
            authorizeBackfill ? RunInvocation.ApplyTask : RunInvocation.ConfiguredTask);

    private async Task<MetaTaggerRunSummary> RunSerializedAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken,
        MetaTaggerRunOptions? requestedOptions,
        RunInvocation invocation)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _pendingCleanup = null;
            return await RunCoordinatedAsync(progress, cancellationToken, requestedOptions, invocation).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<MetaTaggerRunSummary> RunCoordinatedAsync(
        IProgress<double> progress,
        CancellationToken cancellationToken,
        MetaTaggerRunOptions? requestedOptions,
        RunInvocation invocation,
        List<MetaTaggerPreviewChange>? capturedChanges = null,
        List<string>? missingRecordedTags = null)
    {
        var started = _clock.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var sourceConfiguration = _host.GetConfiguration();
        var validation = PluginConfigurationValidator.Validate(sourceConfiguration);
        foreach (var error in validation.Errors)
        {
            _logger.LogWarning("Meta Tagger configuration issue: {ConfigurationIssue}", error);
        }

        var configuredActions = OneTimeActionSnapshot.Capture(sourceConfiguration);
        var selectedActions = invocation is RunInvocation.DefaultScheduled
            ? configuredActions.Selected
            : MetaTaggerOneTimeAction.None;
        var options = requestedOptions ?? ResolveOptions(
            sourceConfiguration,
            invocation == RunInvocation.PostScan ? default : configuredActions);
        var configuration = CloneConfiguration(sourceConfiguration);
        var uncertainInstallation = configuration.Installation?.Origin == InstallationOrigin.Uncertain;
        if (uncertainInstallation && !options.ClearGeneratedTags)
        {
            options = WithPreviewOnly(options);
        }
        configuration.ClaimExistingGeneratedTagsForCleanup |= invocation is RunInvocation.ConfiguredDefault or RunInvocation.DefaultScheduled or RunInvocation.PostScan
            && configuredActions.Claim;
        if (options.ClearGeneratedTags)
        {
            configuration.StaleTagMode = StaleTagMode.Remove;
            configuration.ClaimExistingGeneratedTagsForCleanup = false;
        }

        var budget = new MetaTaggerRunBudget(configuration, started);
        var previewChanges = new List<MetaTaggerPreviewChange>();

        var summary = new MetaTaggerRunSummary
        {
            ConfigurationRevision = sourceConfiguration.ConfigurationRevision,
            LastRunUtc = started,
            Invocation = options.Invocation ?? invocation.ToString(),
            RunMode = options.ClearGeneratedTags ? "ClearGeneratedTags" : options.RunMode.ToString(),
            PreviewOnly = options.PreviewOnly
        };
        if (!options.ClearGeneratedTags) { GenerationPolicy.DescribeGenerationState(summary, configuration.Installation); }

        var record = CreateRunRecord(summary,
            options.ClearGeneratedTags ? (options.PreviewOnly ? "Cleanup preview" : "Cleanup apply") : (options.PreviewOnly ? "Preview" : "Apply"),
            options.CleanupItemId?.ToString("N") ?? (options.ClearGeneratedTags ? "Entire library" : "Configured item types across all libraries"),
            summary.Invocation, options.ClearGeneratedTags ? [] : GetIncludedItemTypes(configuration).Select(type => type.ToString()).ToArray(), configuration);
        MetaTaggerRunCursor? activeCursor = null;
        await PublishHistoryAsync(record).ConfigureAwait(false);
        try
        {
            if (!configuration.IsEnabled && !options.ClearGeneratedTags)
            {
                summary.Outcome = "Disabled";
                _logger.LogInformation("Meta Tagger is disabled; skipping run.");
                return summary;
            }

            var includedItemTypes = options.ClearGeneratedTags ? [] : GetIncludedItemTypes(configuration);
            if (includedItemTypes.Length == 0 && !options.ClearGeneratedTags)
            {
                summary.Outcome = "No item types selected";
                _logger.LogInformation("Meta Tagger has no enabled item types; skipping run.");
                return summary;
            }

            var loadedState = await LoadStateAsync(configuration, cancellationToken).ConfigureAwait(false);
            var state = loadedState.State;
            // An unreadable ledger stays untouched so its records can be recovered; this run only previews.
            var ledgerUnreadable = loadedState.ForcePreviewOnly;
            var cycleDegraded = loadedState.ForcePreviewOnly || uncertainInstallation;
            if (uncertainInstallation && !options.ClearGeneratedTags) { summary.Outcome = "Preview fallback"; }
            if (loadedState.ForcePreviewOnly)
            {
                options = WithPreviewOnly(options);
                summary.PreviewOnly = true;
                summary.Outcome = "Preview fallback";
            }

            if (!options.PreviewOnly && configuration.StaleTagMode == StaleTagMode.Remove)
            {
                var ledgerPreparation = await EnsureLedgerWritableAsync(
                        state,
                        configuration,
                        options,
                        cancellationToken)
                    .ConfigureAwait(false);
                options = ledgerPreparation.Options;
                cycleDegraded |= ledgerPreparation.ForcePreviewOnly;
                summary.PreviewOnly = options.PreviewOnly;
                if (ledgerPreparation.ForcePreviewOnly) { summary.Outcome = "Preview fallback"; }
            }

            var source = invocation switch
            {
                RunInvocation.PostScan => GenerationSource.PostScan,
                RunInvocation.ApplyTask => GenerationSource.ApplyTask,
                _ => GenerationSource.Configured
            };
            var generation = await _generation.PrepareLibraryAsync(configuration, options,
                invocation is RunInvocation.ExplicitOptions or RunInvocation.ApplyTask, source,
                budget, summary, cancellationToken).ConfigureAwait(false);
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
            var runProfileKey = CreateRunProfileKey(configuration, options, includedItemTypes, generation);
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
                cursorChanged = !ledgerUnreadable;
            }
            else if (cursor!.PendingItemIds.Skip(cursor.NextIndex).Any(id => !scopedItemIds.Contains(id)))
            {
                cursor.PendingItemIds = cursor.PendingItemIds.Skip(cursor.NextIndex).Where(scopedItemIds.Contains).ToArray();
                cursor.NextIndex = 0;
                cursorChanged = !ledgerUnreadable && !options.PreviewOnly;
            }

            var generationSnapshot = await generation.StartAsync(cursorChanged,
                () => _stateStore.SaveAsync(state, cancellationToken), cancellationToken).ConfigureAwait(false);
            activeCursor = cursor;
            var startingIndex = cursor!.NextIndex;
            var cycleSize = ItemsRemaining(cursor);
            summary.ItemsRemaining = cycleSize;
            var itemContext = new LibraryItemContext(configuration, state, cursor, runProfileKey, [], options, generationSnapshot, budget, started, summary);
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

            if (!ledgerUnreadable) { await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false); }
            stopwatch.Stop();
            summary.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;

            CompleteOutcome(summary);
            await _stateStore.SaveSummaryAsync(summary, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            capturedChanges?.AddRange(previewChanges);
            var acknowledgedActions = IsCompletedCycle(summary, cycleDegraded)
                ? selectedActions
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

    private static string CreateRunProfileKey(
        PluginConfiguration configuration,
        MetaTaggerRunOptions options,
        IEnumerable<BaseItemKind> includedItemTypes,
        GenerationPolicy.LibraryPlan generation)
    {
        var canonical = new StringBuilder();
        AppendProfileValue(canonical, "1");
        // Keep the v0.2.0 profile identity across releases so its cursors can
        // resume after import and after an offline downgrade.
        AppendProfileValue(canonical, "0.2.0");
        AppendProfileValue(canonical, ((int)options.RunMode).ToString(CultureInfo.InvariantCulture));
        AppendProfileValue(canonical, options.PreviewOnly ? "1" : "0");
        AppendProfileValue(canonical, options.Force ? "1" : "0");
        if (!options.ClearGeneratedTags)
        {
            AppendProfileValue(canonical, generation.BaselineProfile);
            AppendProfileValue(canonical, generation.AuthorizedTypes);
            AppendProfileValue(canonical, generation.Mode);
        }
        if (options.ClearGeneratedTags)
        {
            AppendProfileValue(canonical, "cleanup");
            AppendProfileValue(canonical, options.CleanupItemId?.ToString("N") ?? "all");
            foreach (var itemId in (options.ApprovedCleanupChanges?.Keys ?? []).Order(StringComparer.Ordinal))
            {
                AppendProfileValue(canonical, itemId);
            }
        }

        var canonicalItemTypes = includedItemTypes
            .OrderBy(itemType => (int)itemType)
            .ToArray();
        AppendProfileValue(canonical, canonicalItemTypes.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var itemType in canonicalItemTypes)
        {
            AppendProfileValue(canonical, ((int)itemType).ToString(CultureInfo.InvariantCulture));
        }

        AppendProfileValue(canonical, configuration.GeneratedTagPrefix);
        AppendProfileValue(canonical, configuration.TagSeparator);
        AppendProfileValue(canonical, configuration.ManualTagPrefix);
        AppendProfileValue(canonical, configuration.EnableGenres ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableParentalRating ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableExistingTagsAsKeywords ? "1" : "0");
        if (configuration.EnableExistingTagsAsKeywords)
        {
            AppendProfileValue(canonical, configuration.MaxKeywordTagsPerItem.ToString(CultureInfo.InvariantCulture));
            var canonicalExcludedPrefixes = PluginConfigurationValidator.GetExcludedKeywordPrefixes(configuration)
                .Select(prefix => prefix.ToLowerInvariant())
                .Order(StringComparer.Ordinal)
                .ToArray();
            AppendProfileValue(canonical, canonicalExcludedPrefixes.Length.ToString(CultureInfo.InvariantCulture));
            foreach (var excludedPrefix in canonicalExcludedPrefixes)
            {
                AppendProfileValue(canonical, excludedPrefix);
            }
        }

        AppendProfileValue(canonical, configuration.EnableStudios ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableProductionCountries ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableProviderIds ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableProductionYear ? "1" : "0");
        if (configuration.EnableAudioLanguages || configuration.EnableSubtitleLanguages)
        {
            AppendProfileValue(canonical, "track-languages");
            AppendProfileValue(canonical, configuration.EnableAudioLanguages ? "1" : "0");
            AppendProfileValue(canonical, configuration.EnableSubtitleLanguages ? "1" : "0");
        }
        AppendProfileValue(canonical, configuration.IncludeParentSeriesMetadataOnEpisodes ? "1" : "0");
        AppendProfileValue(canonical, configuration.ClaimExistingGeneratedTagsForCleanup ? "1" : "0");
        AppendProfileValue(canonical, ((int)configuration.StaleTagMode).ToString(CultureInfo.InvariantCulture));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return "v1-" + Convert.ToHexString(hash).ToLower(CultureInfo.InvariantCulture);
    }

    private static void AppendProfileValue(StringBuilder builder, string value)
    {
        builder
            .Append(value.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(value)
            .Append(';');
    }

    private static void AddCounts(MetaTaggerRunSummary summary, TagMergeResult merge, PluginConfiguration configuration)
    {
        summary.TagsAdded += merge.AddedTags.Count;
        summary.TagsRemoved += merge.RemovedTags.Count;
        summary.StaleTagsPreviewed += merge.PreviewRemovedTags.Count;
        summary.LegacyTagsKept += merge.LegacyTagsKept.Count;
        summary.LegacyTagsClaimed += merge.LegacyTagsClaimed.Count;

        foreach (var tag in merge.AddedTags)
        {
            var source = TagFormat.TryGetGeneratedSource(tag, configuration);
            if (source is null)
            {
                continue;
            }

            summary.TagsAddedBySource[source] = summary.TagsAddedBySource.TryGetValue(source, out var count)
                ? count + 1
                : 1;
        }
    }

    private async Task<(MetaTaggerState State, bool ForcePreviewOnly)> LoadStateAsync(
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        try
        {
            var state = await _stateStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            return (state, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Meta Tagger could not read its tracking ledger; forcing preview-safe cleanup.");
            configuration.StaleTagMode = configuration.StaleTagMode == StaleTagMode.Remove
                ? StaleTagMode.Preview
                : configuration.StaleTagMode;
            return (new MetaTaggerState(), true);
        }
    }

    private async Task<(MetaTaggerRunOptions Options, bool ForcePreviewOnly)> EnsureLedgerWritableAsync(
        MetaTaggerState state,
        PluginConfiguration configuration,
        MetaTaggerRunOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
            return (options, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Meta Tagger could not write its tracking ledger; forcing preview-only cleanup.");
            configuration.StaleTagMode = StaleTagMode.Preview;
            return (WithPreviewOnly(options), true);
        }
    }

    private static MetaTaggerRunOptions ResolveOptions(
        PluginConfiguration configuration,
        OneTimeActionSnapshot configuredActions)
    {
        return new MetaTaggerRunOptions
        {
            RunMode = configuredActions.Rebuild
                ? MetadataTagRunMode.RebuildTrackingLedger
                : configuredActions.Force
                    ? MetadataTagRunMode.FullScan
                    : configuration.DefaultRunMode,
            PreviewOnly = configuration.PreviewOnly,
            Force = configuredActions.Force
        };
    }

    private static bool IsCompletedCycle(
        MetaTaggerRunSummary summary,
        bool cycleDegraded)
    {
        return summary.ItemsRemaining == 0
            && !summary.BudgetLimitReached
            && !cycleDegraded;
    }

    private static MetaTaggerRunOptions WithPreviewOnly(MetaTaggerRunOptions options)
    {
        return new MetaTaggerRunOptions
        {
            RunMode = options.RunMode,
            PreviewOnly = true,
            Force = options.Force,
            ClearGeneratedTags = options.ClearGeneratedTags,
            CleanupItemId = options.CleanupItemId,
            ApprovedCleanupChanges = options.ApprovedCleanupChanges
        };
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

    private enum RunInvocation
    {
        ConfiguredDefault,
        ExplicitOptions,
        ApplyTask,
        ConfiguredTask,
        DefaultScheduled,
        PostScan
    }

    private readonly record struct OneTimeActionSnapshot(
        bool Force,
        bool Rebuild,
        bool Claim)
    {
        public MetaTaggerOneTimeAction Selected
        {
            get
            {
                var selected = Rebuild
                    ? MetaTaggerOneTimeAction.Rebuild
                    : Force
                        ? MetaTaggerOneTimeAction.Force
                        : MetaTaggerOneTimeAction.None;
                return Claim ? selected | MetaTaggerOneTimeAction.Claim : selected;
            }
        }

        public static OneTimeActionSnapshot Capture(PluginConfiguration configuration)
        {
            return new OneTimeActionSnapshot(
                configuration.ForceFullScanOnNextRun,
                configuration.RebuildTrackingLedgerOnNextRun,
                configuration.ClaimExistingGeneratedTagsOnNextRun);
        }
    }
}
