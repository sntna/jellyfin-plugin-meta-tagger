using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.MetaTagger;

internal enum GenerationItemEligibility
{
    NotChecked,
    Eligible,
    BackfillRequired,
    BaselineUnavailable,
    InstallationUnavailable,
    AuthorizationUnavailable
}

internal enum GenerationSource { Configured, ApplyTask, PostScan }

internal sealed class GenerationPolicy(
    IGenerationBaselineStore store,
    Func<Guid, GenerationState, InstallationState> saveGeneration,
    Func<IReadOnlyList<BaseItem>> getLibrary,
    IMetaTaggerClock clock)
{
    internal static async Task<Snapshot> LoadAsync(IGenerationBaselineStore store, InstallationState? installation,
        CancellationToken cancellationToken, GenerationSource source = GenerationSource.Configured)
    {
        var ids = await LoadBaselineItemIdsAsync(store, installation?.Generation, cancellationToken).ConfigureAwait(false);
        return new Snapshot(installation, source, ids);
    }

    // Null means a recorded baseline whose item IDs could not be verified, which is not
    // the same as a library that had no items when the baseline was captured.
    private static Task<string[]?> LoadBaselineItemIdsAsync(IGenerationBaselineStore stateStore,
        GenerationState? generation, CancellationToken cancellationToken)
    {
        return generation is { BaselineComplete: true }
            ? stateStore.LoadBaselineAsync(generation.BaselineItemCount, generation.BaselineChecksum, cancellationToken)
            : Task.FromResult<string[]?>([]);
    }

    // A recorded baseline whose stored item IDs cannot be verified proves nothing, so neither
    // the reported status nor a run summary may present it as a baseline to act on.
    private static MetaTaggerGenerationStatus UnverifiableBaselineStatus
        => new() { Status = "AuthorizationUnavailable", BaselineStatus = "Unavailable" };

    private static void DescribeUnverifiableBaseline(MetaTaggerRunSummary summary)
    {
        summary.BaselineStatus = UnverifiableBaselineStatus.BaselineStatus;
        summary.BaselineItemCount = UnverifiableBaselineStatus.BaselineItemCount;
    }

    internal const string BaselineUnavailableOutcome = "Baseline unavailable";

    // Explicit Apply requests grant Backfill. Versions before run handles recorded dashboard Apply as ExplicitOptions.
    private static readonly HashSet<string> BackfillInvocations = new[] { RunRequest.Apply, RunRequest.DashboardApply, RunRequest.ItemApply }
        .Where(request => request.GrantsBackfill).Select(request => request.Invocation)
        .Append("ExplicitOptions").ToHashSet(StringComparer.Ordinal);

    // A recorded explicit Apply that stopped before verifying the library baseline granted nothing.
    // Only retrying explicit Apply can authorize Backfill for the items it did not reach.
    internal static bool NeedsBackfillAuthorization(string operation, string invocation, MetaTaggerRunSummary summary)
        => operation == "Apply" && BackfillInvocations.Contains(invocation)
            && summary.BaselineStatus is "NotCaptured" or "Incomplete" && summary.BackfillAuthorization == "None";

    private static void MarkBaselineUnavailable(MetaTaggerRunSummary summary)
    {
        DescribeUnverifiableBaseline(summary);
        summary.Outcome = BaselineUnavailableOutcome;
    }

    internal static MetaTaggerGenerationStatus GenerationStatus(InstallationState? installation)
    {
        if (installation is null || installation.Origin == InstallationOrigin.Uncertain)
        {
            return new() { Status = "InstallationUnavailable", BaselineStatus = "Unavailable" };
        }
        var generation = installation.Generation;
        if (generation is { IsValid: false })
        {
            return new() { Status = "AuthorizationUnavailable", BaselineStatus = "Unavailable" };
        }
        return new()
        {
            BaselineStatus = generation is null ? "NotCaptured" : generation.BaselineComplete ? "Complete" : "Incomplete",
            BaselineItemCount = generation?.BaselineComplete == true ? generation.BaselineItemCount : null,
            EligibilityRevision = generation?.Revision ?? 0,
            AuthorizedItemTypes = generation?.AuthorizedItemTypes?.ToArray() ?? [],
            AuthorizedItemIds = generation?.AuthorizedItemIds?.ToArray() ?? [],
            PriorGenerationEligibility = installation.PriorGenerationEligibility?.Copy()
        };
    }

    internal static void DescribeGenerationState(MetaTaggerRunSummary summary, InstallationState? installation)
    {
        var status = GenerationStatus(installation);
        summary.BaselineStatus = status.BaselineStatus;
        summary.BaselineItemCount = status.BaselineItemCount;
        summary.EligibilityRevision = status.EligibilityRevision;
    }

    internal async Task<MetaTaggerGenerationStatus> StatusAsync(InstallationState? installation, CancellationToken cancellationToken)
    {
        var status = GenerationStatus(installation);
        if (status.BaselineStatus != "Complete") { return status; }
        // The recorded count and checksum cannot show on their own that the stored item IDs
        // are the ones they describe, and a baseline failing that check withholds generation.
        var baselineItemIds = await LoadBaselineItemIdsAsync(store, installation?.Generation, cancellationToken)
            .ConfigureAwait(false);
        return baselineItemIds is null ? UnverifiableBaselineStatus : status;
    }

    internal static BaseItemKind[] GetIncludedItemTypes(PluginConfiguration configuration)
    {
        var itemTypes = new List<BaseItemKind>();

        if (configuration.IncludeMovies)
        {
            itemTypes.Add(BaseItemKind.Movie);
        }

        if (configuration.IncludeSeries)
        {
            itemTypes.Add(BaseItemKind.Series);
        }

        if (configuration.IncludeEpisodes)
        {
            itemTypes.Add(BaseItemKind.Episode);
        }

        if (configuration.IncludeVideos)
        {
            itemTypes.Add(BaseItemKind.Video);
        }

        return itemTypes.ToArray();
    }

    internal async Task CaptureAsync(PluginConfiguration configuration, MetaTaggerRunBudget budget,
        MetaTaggerRunSummary summary, CancellationToken cancellationToken)
    {
        var installation = configuration.Installation;
        DescribeGenerationState(summary, installation);
        if (installation is null || installation.Origin == InstallationOrigin.Uncertain
            || installation.Generation?.BaselineComplete == true) { return; }
        cancellationToken.ThrowIfCancellationRequested();
        if (budget.ShouldStopBeforeItem(summary, clock.UtcNow, out var reason))
        {
            MetaTaggerRunBudget.MarkBudgetLimitReached(summary, reason, 0);
            return;
        }
        var items = getLibrary();
        var selectedTypes = GetIncludedItemTypes(configuration).Select(type => type.ToString()).ToHashSet(StringComparer.Ordinal);
        var itemsRemaining = items.Where(item => selectedTypes.Contains(GenerationItemType(item)))
            .Select(item => item.Id).Distinct().Count();
        // Recapturing an incomplete baseline keeps membership recorded earlier, so an item
        // that is temporarily absent from the library does not become a later addition. A
        // baseline captured before the item IDs moved records them in the saved policy, which
        // is the only place this recapture can read that membership from.
        var ids = new HashSet<string>(
            await store.LoadBaselineAsync(installation.Generation?.BaselineItemCount,
                installation.Generation?.BaselineChecksum, cancellationToken).ConfigureAwait(false)
                ?? installation.Generation?.BaselineItemIds ?? [],
            StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.ShouldStopBeforeItem(summary, clock.UtcNow, out reason))
            {
                MetaTaggerRunBudget.MarkBudgetLimitReached(summary, reason, itemsRemaining);
                return;
            }
            ids.Add(item.Id.ToString("N"));
        }
        var generation = installation.Generation?.Copy() ?? new GenerationState
        {
            AuthorizedItemTypes = [], AuthorizedItemIds = []
        };
        var baselineItemIds = ids.Order(StringComparer.Ordinal).ToArray();
        generation.Revision++;
        generation.BaselineItemCount = baselineItemIds.Length;
        generation.BaselineChecksum = MetaTaggerStateStore.ComputeBaselineChecksum(baselineItemIds);
        generation.BaselineComplete = true;
        // The relocated file now records the item IDs, so the saved policy stops carrying them.
        generation.BaselineItemIds = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (budget.ShouldStopBeforeItem(summary, clock.UtcNow, out reason))
        {
            MetaTaggerRunBudget.MarkBudgetLimitReached(summary, reason, itemsRemaining);
            return;
        }
        // The item IDs must be readable before the saved policy claims this baseline.
        // A configuration that records a baseline its file cannot reproduce is not trusted.
        await store.SaveBaselineAsync(baselineItemIds, cancellationToken).ConfigureAwait(false);
        configuration.Installation = saveGeneration(installation.InstallationId, generation);
        DescribeGenerationState(summary, configuration.Installation);
        cancellationToken.ThrowIfCancellationRequested();
        if (budget.ShouldStopBeforeItem(summary, clock.UtcNow, out reason))
        {
            MetaTaggerRunBudget.MarkBudgetLimitReached(summary, reason, itemsRemaining);
        }
    }

    internal async Task<LibraryPlan?> PrepareLibraryAsync(PluginConfiguration configuration, MetaTaggerRunOptions options,
        bool explicitApply, GenerationSource source, MetaTaggerRunBudget budget, MetaTaggerRunSummary summary,
        CancellationToken cancellationToken)
    {
        if (!options.ClearGeneratedTags)
        {
            await CaptureAsync(configuration, budget, summary, cancellationToken).ConfigureAwait(false);
            if (summary.BudgetLimitReached) { return null; }
        }

        var installation = configuration.Installation;
        var generation = installation?.Generation;
        var generate = !options.ClearGeneratedTags && options.RunMode != MetadataTagRunMode.RebuildTrackingLedger;
        var snapshot = generate ? await LoadAsync(store, installation, cancellationToken, source).ConfigureAwait(false) : null;
        var grant = generate && explicitApply && !options.PreviewOnly && source != GenerationSource.PostScan
            && installation?.Origin != InstallationOrigin.Uncertain;
        if (grant)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!snapshot!.RequireBaseline(summary)) { return null; }
            if (budget.ShouldStopBeforeItem(summary, clock.UtcNow, out var reason))
            {
                MetaTaggerRunBudget.MarkBudgetLimitReached(summary, reason, 0);
                return null;
            }
        }
        if (snapshot?.BaselineUnreadable == true) { DescribeUnverifiableBaseline(summary); }

        // A single-item grant never changes a library profile. A new type grant must
        // replace even a cursor left behind by a failed attempt to publish that grant.
        var types = grant ? GetIncludedItemTypes(configuration).Select(type => type.ToString()).ToArray() : [];
        var authorized = generation?.AuthorizedItemTypes ?? [];
        var restart = types.Except(authorized, StringComparer.Ordinal).Any();
        var effective = restart ? authorized.Union(types, StringComparer.Ordinal) : authorized;
        var mode = source == GenerationSource.PostScan ? "post-scan" : grant ? "backfill" : "automatic";
        return new LibraryPlan(generation?.BaselineComplete == true, effective, mode, restart, snapshot,
            grant ? token => Grant(configuration, snapshot!, types, null, summary, token) : null);
    }

    internal sealed class LibraryPlan(bool captured, IEnumerable<string> types, string mode, bool restart,
        Snapshot? snapshot, Action<CancellationToken>? grant)
    {
        internal bool RestartCycle { get; } = restart;
        internal string BaselineProfile { get; } = captured ? "1" : "0";
        internal string AuthorizedTypes { get; } = string.Join(',', types.Order(StringComparer.Ordinal));
        internal string Mode { get; } = mode;

        internal async Task<Snapshot?> StartAsync(Func<Task> startCycle, CancellationToken cancellationToken)
        {
            // A new grant always needs a durable queue, even on retry after a failed configuration save.
            await startCycle().ConfigureAwait(false);
            grant?.Invoke(cancellationToken);
            return snapshot;
        }
    }

    internal bool GrantItem(PluginConfiguration configuration, Snapshot snapshot, Guid itemId,
        MetaTaggerRunSummary summary, CancellationToken cancellationToken)
    {
        if (!snapshot.RequireBaseline(summary)) { return false; }
        Grant(configuration, snapshot, [], itemId, summary, cancellationToken);
        return true;
    }

    private void Grant(PluginConfiguration configuration, Snapshot snapshot, string[] itemTypes, Guid? itemId,
        MetaTaggerRunSummary summary, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var installation = configuration.Installation!;
        var generation = installation.Generation!;
        if (itemTypes.Except(generation.AuthorizedItemTypes!, StringComparer.Ordinal).Any()
            || itemId is { } target && !generation.AuthorizedItemIds!.Contains(target.ToString("N"), StringComparer.OrdinalIgnoreCase))
        {
            var updated = generation.Copy();
            updated.AuthorizedItemTypes = generation.AuthorizedItemTypes!.Union(itemTypes, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            updated.AuthorizedItemIds = generation.AuthorizedItemIds!
                .Union(itemId is { } id ? [id.ToString("N")] : [], StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal).ToArray();
            updated.Revision++;
            configuration.Installation = saveGeneration(installation.InstallationId, updated);
            snapshot.IncludeGrant(itemTypes, itemId);
        }
        summary.BackfillAuthorization = itemId.HasValue ? "Single item" : "Item types";
        summary.AuthorizedItemTypes = itemTypes;
        summary.AuthorizedItemId = itemId?.ToString("N");
        DescribeGenerationState(summary, configuration.Installation);
    }

    internal sealed class Snapshot
    {
        private readonly GenerationItemEligibility? _unavailable;
        private readonly bool _baselineComplete;
        private readonly HashSet<string> _authorizedTypes = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _authorizedIds = [];
        private readonly HashSet<Guid> _baselineIds = [];

        internal Snapshot(InstallationState? installation, GenerationSource source,
            string[]? baselineItemIds)
        {
            _baselineComplete = installation?.Generation?.BaselineComplete == true;
            BaselineUnreadable = _baselineComplete && baselineItemIds is null;
            if (installation is null || installation.Origin == InstallationOrigin.Uncertain)
            {
                _unavailable = GenerationItemEligibility.InstallationUnavailable;
                return;
            }

            var generation = installation.Generation;
            if (generation is { IsValid: false })
            {
                _unavailable = GenerationItemEligibility.AuthorizationUnavailable;
                return;
            }

            if (BaselineUnreadable)
            {
                // A recorded baseline whose stored item IDs cannot be verified proves nothing.
                _unavailable = GenerationItemEligibility.AuthorizationUnavailable;
                return;
            }

            _authorizedTypes.UnionWith(generation?.AuthorizedItemTypes ?? []);
            foreach (var id in generation?.AuthorizedItemIds ?? []) { _authorizedIds.Add(Guid.ParseExact(id, "N")); }
            if (_baselineComplete)
            {
                foreach (var id in baselineItemIds!) { _baselineIds.Add(Guid.ParseExact(id, "N")); }
            }

            var prior = installation.PriorGenerationEligibility;
            var priorApply = source == GenerationSource.PostScan ? prior?.PostScanApply
                : source == GenerationSource.ApplyTask ? prior?.ApplyTask : prior?.ConfiguredApply;
            if (priorApply == true) { _authorizedTypes.UnionWith(prior?.IncludedItemTypes ?? []); }
        }

        internal bool BaselineUnreadable { get; }

        internal void IncludeGrant(string[] types, Guid? itemId)
        {
            _authorizedTypes.UnionWith(types);
            if (itemId is { } id) { _authorizedIds.Add(id); }
        }

        internal bool CanCaptureOrUseBaseline(MetaTaggerRunSummary summary)
            => !_baselineComplete || RequireBaseline(summary);

        internal bool RequireBaseline(MetaTaggerRunSummary summary)
        {
            if (_baselineComplete && _unavailable is null) { return true; }
            MarkBaselineUnavailable(summary);
            return false;
        }

        internal GenerationItemEligibility Decide(BaseItem item, MetaTaggerStateItem? entry)
        {
            if (_unavailable is { } unavailable) { return unavailable; }
            if (_authorizedTypes.Contains(GenerationItemType(item))) { return GenerationItemEligibility.Eligible; }
            var itemId = item.Id;
            if (_authorizedIds.Contains(itemId)) { return GenerationItemEligibility.Eligible; }
            if (!_baselineComplete) { return GenerationItemEligibility.BaselineUnavailable; }
            if (!_baselineIds.Contains(itemId)) { return GenerationItemEligibility.Eligible; }
            // Backfill authorization withholds existing library items the plugin has never tagged.
            // An item whose records hold a confirmed write by this plugin is already managed, so
            // re-applying to it is maintenance rather than backfill.
            return entry?.LastWriteUtc is not null && entry.LastAppliedTags?.Length > 0
                ? GenerationItemEligibility.Eligible : GenerationItemEligibility.BackfillRequired;
        }

        // Only a type grant restarts a library cycle, so a cycle may have skipped an item before its own grant.
        internal bool MayHaveSkipped(BaseItem item, MetaTaggerStateItem? entry)
            => Decide(item, entry) != GenerationItemEligibility.Eligible
                || (_authorizedIds.Contains(item.Id) && !_authorizedTypes.Contains(GenerationItemType(item)));
    }

    internal static string GenerationItemType(BaseItem item) => item switch
    {
        Movie => "Movie", Series => "Series", Episode => "Episode", Video => "Video", _ => item.GetType().Name
    };
}
