using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generation_OnlyTypeGrantsChangeThePreviewCycle(bool libraryApply)
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        var policy = Policy(plugin, [movie]);
        var config = plugin.Configuration;
        Task<GenerationPolicy.LibraryPlan?> Preview() => policy.PrepareLibraryAsync(config, new(),
            explicitApply: false, GenerationSource.Configured, new(config, DateTimeOffset.UtcNow),
            new(), CancellationToken.None);
        var before = await Preview();
        Assert.Empty(before!.AuthorizedTypes);
        var snapshot = await before.StartAsync(false, () => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot!.Decide(movie, null));

        if (libraryApply) { await LibraryAsync(plugin, [movie], new(), explicitApply: true); }
        else { Assert.True(policy.GrantItem(config, await SnapshotAsync(plugin), movie.Id, new(), CancellationToken.None)); }

        var after = await Preview();
        Assert.Equal(libraryApply ? "Movie" : "", after!.AuthorizedTypes);
        Assert.Equal(before.Mode, after.Mode);
        Assert.Equal(before.BaselineProfile, after.BaselineProfile);
    }

    [Fact]
    public async Task Generation_NoItemGrantBeforeCaptureOrAfterLosingTheBaseline()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        var policy = Policy(plugin, [movie]);
        var before = await SnapshotAsync(plugin);
        Assert.Equal(GenerationItemEligibility.BaselineUnavailable, before.Decide(movie, null));
        Assert.False(policy.GrantItem(plugin.Configuration, before, movie.Id, new(), CancellationToken.None));
        await CaptureAsync(plugin, [movie]);
        File.Delete(Path.Combine(_directory, "meta-tagger-baseline.json"));

        var revalidated = await SnapshotAsync(plugin);
        var summary = new MetaTaggerRunSummary();
        Assert.False(policy.GrantItem(plugin.Configuration, revalidated, movie.Id, summary, CancellationToken.None));
        Assert.Equal("Baseline unavailable", summary.Outcome);
        Assert.Equal("None", summary.BackfillAuthorization);
        Assert.Empty(CreatePersistedPlugin().Configuration.Installation!.Generation!.AuthorizedItemIds!);
    }

    [Fact]
    public async Task Generation_CancelledAfterCursorSaveLeavesScopeUnauthorizedForRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var plugin = CreateFreshGenerationPlugin();
        var config = plugin.Configuration;
        var movie = new Movie { Id = Guid.NewGuid() };
        var policy = Policy(plugin, [movie]);
        var plan = await policy.PrepareLibraryAsync(config, new() { PreviewOnly = false }, true,
            GenerationSource.ApplyTask, new(config, DateTimeOffset.UtcNow), new(), cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan!.StartAsync(false,
            cancellation.CancelAsync, cancellation.Token));

        var reopened = CreatePersistedPlugin();
        var status = await StatusAsync(reopened);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Equal("Complete", status.BaselineStatus);
        var retry = await LibraryAsync(reopened, [movie], new(), explicitApply: true);
        Assert.Equal(GenerationItemEligibility.Eligible, retry!.Decide(movie, null));
        Assert.Equal(["Movie"], (await StatusAsync(CreatePersistedPlugin())).AuthorizedItemTypes);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("unavailable")]
    [InlineData("time-limit")]
    public async Task Generation_InterruptedCaptureLeavesNoGrantOrEmptyBaseline(string failure)
    {
        var plugin = CreateFreshGenerationPlugin();
        var config = plugin.Configuration;
        config.MaxRunMinutes = 1;
        var clock = new ItemApprovalClock();
        using var cancellation = new CancellationTokenSource();
        var movie = new Movie { Id = Guid.NewGuid() };
        var policy = new GenerationPolicy(new MetaTaggerStateStore(_directory), plugin.SaveGenerationState, () =>
        {
            if (failure == "cancelled") { cancellation.Cancel(); }
            if (failure == "unavailable") { throw new IOException(); }
            clock.UtcNow += TimeSpan.FromMinutes(2);
            return [movie];
        }, clock);
        var summary = new MetaTaggerRunSummary();
        var prepare = policy.PrepareLibraryAsync(config, new() { PreviewOnly = false }, true,
            GenerationSource.Configured, new(config, clock.UtcNow), summary, cancellation.Token);
        if (failure == "cancelled") { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepare); }
        else if (failure == "unavailable") { await Assert.ThrowsAsync<IOException>(() => prepare); }
        else
        {
            Assert.Null(await prepare);
            Assert.Equal("max-run-minutes", summary.BudgetLimitReason);
            Assert.Equal(1, summary.ItemsRemaining);
        }

        var reopened = CreatePersistedPlugin();
        var status = await StatusAsync(reopened);
        Assert.Equal("NotCaptured", status.BaselineStatus);
        Assert.Empty(status.AuthorizedItemIds);
        Assert.Empty(status.AuthorizedItemTypes);
        var retry = await LibraryAsync(reopened, [movie], new(), explicitApply: false);
        Assert.Equal(GenerationItemEligibility.BackfillRequired, retry!.Decide(movie, null));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("id")]
    [InlineData("baseline")]
    public async Task Generation_EligibilitySnapshot_RefreshesForEachRun(string change)
    {
        var movie = new Movie { Id = Guid.Parse("abcdef00-0000-0000-0000-000000000001") };
        var plugin = CreateFreshGenerationPlugin();
        await CaptureAsync(plugin, [movie]);
        var first = await SnapshotAsync(plugin);
        var generation = plugin.Configuration.Installation!.Generation!;
        if (change == "type") { generation.AuthorizedItemTypes = ["Movie"]; }
        if (change == "id") { generation.AuthorizedItemIds = [movie.Id.ToString("N").ToUpperInvariant()]; }
        if (change == "baseline") { TestInstallation.RecordBaseline(generation, []); }
        generation.Revision++;
        var second = await SnapshotAsync(plugin);

        Assert.Equal(GenerationItemEligibility.BackfillRequired, first.Decide(movie, null));
        Assert.Equal(GenerationItemEligibility.Eligible, second.Decide(movie, null));
    }

    [Fact]
    public async Task Generation_InvalidBaseline_BlocksEvenAuthorizedTypes()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        await LibraryAsync(plugin, [movie], new(), explicitApply: true);
        File.Delete(Path.Combine(_directory, "meta-tagger-baseline.json"));

        var snapshot = await SnapshotAsync(CreatePersistedPlugin());

        Assert.Equal(GenerationItemEligibility.AuthorizationUnavailable, snapshot.Decide(movie, null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Generation_ItemGrantKeepsAutomaticBoundaryAcrossRestart(bool checkFirst, bool postScan)
    {
        var plugin = CreateFreshGenerationPlugin();
        var target = new Movie { Id = Guid.NewGuid() };
        var excluded = new Movie { Id = Guid.NewGuid() };
        var added = new Movie { Id = Guid.NewGuid() };
        var policy = Policy(plugin, [target, excluded]);
        if (checkFirst)
        {
            await CaptureAsync(plugin, [target, excluded]);
            var preview = await SnapshotAsync(plugin);
            Assert.Equal(GenerationItemEligibility.BackfillRequired, preview.Decide(target, null));
            var status = await StatusAsync(plugin);
            Assert.Empty(status.AuthorizedItemIds);
            Assert.Empty(status.AuthorizedItemTypes);
        }

        await CaptureAsync(plugin, [target, excluded]);
        var summary = new MetaTaggerRunSummary();
        var snapshot = await SnapshotAsync(plugin);
        Assert.True(policy.GrantItem(plugin.Configuration, snapshot, target.Id, summary, CancellationToken.None));
        Assert.Equal("Single item", summary.BackfillAuthorization);
        Assert.Equal(target.Id.ToString("N"), summary.AuthorizedItemId);
        Assert.Equal(GenerationItemEligibility.Eligible, snapshot.Decide(target, null));

        var reopened = CreatePersistedPlugin();
        var source = postScan ? GenerationSource.PostScan : GenerationSource.Configured;
        var automatic = await LibraryAsync(reopened, [target, excluded, added], new(), explicitApply: false, source: source);
        Assert.Equal(GenerationItemEligibility.Eligible, automatic!.Decide(target, null));
        Assert.Equal(GenerationItemEligibility.BackfillRequired, automatic.Decide(excluded, null));
        Assert.Equal(GenerationItemEligibility.Eligible, automatic.Decide(added, null));
        var saved = await StatusAsync(reopened);
        Assert.Equal([target.Id.ToString("N")], saved.AuthorizedItemIds);
        Assert.Empty(saved.AuthorizedItemTypes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generation_ExplicitApply_AcceptsAVerifiedEmptyBaseline(bool libraryApply)
    {
        var plugin = CreateFreshGenerationPlugin();
        await CaptureAsync(plugin, []);
        plugin = CreatePersistedPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        var summary = new MetaTaggerRunSummary();
        if (libraryApply)
        {
            var snapshot = await LibraryAsync(plugin, [movie], summary, explicitApply: true);
            Assert.Equal(GenerationItemEligibility.Eligible, snapshot!.Decide(movie, null));
        }
        else
        {
            Assert.True(Policy(plugin, [movie]).GrantItem(plugin.Configuration, await SnapshotAsync(plugin),
                movie.Id, summary, CancellationToken.None));
        }

        Assert.Equal("Complete", summary.BaselineStatus);
        Assert.Equal(0, summary.BaselineItemCount);
        var status = await StatusAsync(CreatePersistedPlugin());
        Assert.Equal(libraryApply ? ["Movie"] : [], status.AuthorizedItemTypes);
        Assert.Equal(libraryApply ? [] : [movie.Id.ToString("N")], status.AuthorizedItemIds);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Generation_UnverifiableBaselineWithholdsNewGrantsAndRetainsPreviousOnes(bool missing, bool libraryApply)
    {
        var plugin = CreateFreshGenerationPlugin();
        var existing = new Movie { Id = Guid.NewGuid() };
        var withheld = new Movie { Id = Guid.NewGuid() };
        await CaptureAsync(plugin, [existing, withheld]);
        Assert.True(Policy(plugin, []).GrantItem(plugin.Configuration, await SnapshotAsync(plugin),
            existing.Id, new(), CancellationToken.None));
        var path = Path.Combine(_directory, "meta-tagger-baseline.json");
        var baseline = await File.ReadAllTextAsync(path);
        if (missing) { File.Delete(path); }
        else { await File.WriteAllTextAsync(path, $"[\"{existing.Id:N}\",\"{Guid.NewGuid():N}\"]"); }

        plugin = CreatePersistedPlugin();
        var snapshot = await SnapshotAsync(plugin);
        Assert.Equal(GenerationItemEligibility.AuthorizationUnavailable, snapshot.Decide(existing, null));
        var summary = new MetaTaggerRunSummary();
        if (libraryApply)
        {
            Assert.Null(await LibraryAsync(plugin, [existing, withheld], summary, explicitApply: true));
        }
        else
        {
            Assert.False(Policy(plugin, []).GrantItem(plugin.Configuration, snapshot, withheld.Id, summary, CancellationToken.None));
        }
        Assert.Equal("None", summary.BackfillAuthorization);
        Assert.Equal("Baseline unavailable", summary.Outcome);
        Assert.Equal("Unavailable", summary.BaselineStatus);
        Assert.Null(summary.BaselineItemCount);

        await File.WriteAllTextAsync(path, baseline);
        var status = await StatusAsync(CreatePersistedPlugin());
        Assert.Equal("Complete", status.BaselineStatus);
        Assert.Equal([existing.Id.ToString("N")], status.AuthorizedItemIds);
        Assert.Empty(status.AuthorizedItemTypes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generation_LibraryGrantCoversAllSelectedItemsBeforeProcessingAndResumesOnRetry(bool task)
    {
        var plugin = CreateFreshGenerationPlugin();
        plugin.Configuration.MaxWritesPerRun = 1;
        var first = new Movie { Id = Guid.NewGuid() };
        var second = new Movie { Id = Guid.NewGuid() };
        var episode = new Episode { Id = Guid.NewGuid() };
        var policy = Policy(plugin, [first, second, episode]);
        var source = task ? GenerationSource.ApplyTask : GenerationSource.Configured;
        var summary = new MetaTaggerRunSummary();
        var config = plugin.Configuration;
        var plan = await policy.PrepareLibraryAsync(config, new() { PreviewOnly = false },
            true, source, new(config, DateTimeOffset.UtcNow), summary, CancellationToken.None);
        Assert.True(plan!.RestartCycle);
        var snapshot = await plan.StartAsync(false, () => Task.CompletedTask, CancellationToken.None);
        Assert.Equal("Item types", summary.BackfillAuthorization);
        Assert.Equal(["Movie"], summary.AuthorizedItemTypes);
        Assert.Equal(GenerationItemEligibility.Eligible, snapshot!.Decide(first, null));
        Assert.Equal(GenerationItemEligibility.Eligible, snapshot.Decide(second, null));
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(episode, null));

        var reopened = CreatePersistedPlugin();
        var retry = await Policy(reopened, []).PrepareLibraryAsync(reopened.Configuration, new() { PreviewOnly = false },
            true, source, new(config, DateTimeOffset.UtcNow), new(), CancellationToken.None);
        Assert.False(retry!.RestartCycle);
        Assert.Equal(plan.AuthorizedTypes, retry.AuthorizedTypes);
        await retry.StartAsync(false, () => Task.CompletedTask, CancellationToken.None);
        var saved = await StatusAsync(CreatePersistedPlugin());
        Assert.Equal(summary.EligibilityRevision, saved.EligibilityRevision);
        Assert.Equal(["Movie"], saved.AuthorizedItemTypes);
        Assert.Empty(saved.AuthorizedItemIds);
    }

    [Theory]
    [InlineData("configured")]
    [InlineData("post-scan")]
    [InlineData("force-scan")]
    [InlineData("preview")]
    [InlineData("rebuild")]
    [InlineData("cleanup")]
    [InlineData("claim")]
    public async Task Generation_OnlyExplicitEffectiveApplyGrantsBackfill(string operation)
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        plugin.Configuration.ClaimExistingGeneratedTagsForCleanup = operation == "claim";
        var options = new MetaTaggerRunOptions
        {
            PreviewOnly = operation == "preview",
            Force = operation == "force-scan",
            ClearGeneratedTags = operation == "cleanup",
            RunMode = operation is "rebuild" or "claim" ? MetadataTagRunMode.RebuildTrackingLedger : MetadataTagRunMode.Incremental
        };
        var summary = new MetaTaggerRunSummary();
        await LibraryAsync(plugin, [movie], summary, operation is "preview" or "rebuild" or "cleanup" or "claim",
            options, operation == "post-scan" ? GenerationSource.PostScan : GenerationSource.Configured);
        Assert.Equal("None", summary.BackfillAuthorization);
        var reopened = CreatePersistedPlugin();
        var automatic = await LibraryAsync(reopened, [movie], new(), explicitApply: false);
        Assert.Equal(GenerationItemEligibility.BackfillRequired, automatic!.Decide(movie, null));
        var status = await StatusAsync(reopened);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Empty(status.AuthorizedItemIds);
    }

    [Theory]
    [InlineData("no records", "BackfillRequired")]
    [InlineData("no recorded write", "BackfillRequired")]
    [InlineData("no recorded tags", "BackfillRequired")]
    [InlineData("confirmed", "Eligible")]
    public async Task Generation_OnlyConfirmedWritesAllowMaintenanceOfBaselineItems(string records, string expected)
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        await CaptureAsync(plugin, [movie]);
        var snapshot = await SnapshotAsync(plugin);
        var entry = records == "no records" ? null : new MetaTaggerStateItem
        {
            ItemId = movie.Id.ToString("N"),
            LastWriteUtc = records == "no recorded write" ? null : DateTimeOffset.UnixEpoch,
            LastAppliedTags = records == "no recorded tags" ? [] : ["meta:genre:drama"]
        };

        Assert.Equal(expected, snapshot.Decide(movie, entry).ToString());
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(movie, null));
        var status = await StatusAsync(plugin);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Empty(status.AuthorizedItemIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Generation_PostScanUnderAsymmetricPriorEligibilityRequiresConfirmedWrite(bool recordedWrite)
    {
        WriteLegacyConfiguration(previewOnly: false, runAfterLibraryScan: false);
        var plugin = CreatePersistedPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        await CaptureAsync(plugin, [movie]);
        var configured = await SnapshotAsync(plugin);
        var postScan = await SnapshotAsync(plugin, GenerationSource.PostScan);
        var entry = new MetaTaggerStateItem
        {
            LastAppliedTags = ["meta:genre:drama"],
            LastWriteUtc = recordedWrite ? DateTimeOffset.UnixEpoch : null
        };

        Assert.Equal(GenerationItemEligibility.Eligible, configured.Decide(movie, null));
        Assert.Equal(recordedWrite ? GenerationItemEligibility.Eligible : GenerationItemEligibility.BackfillRequired,
            postScan.Decide(movie, entry));
        var status = await StatusAsync(plugin);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Empty(status.AuthorizedItemIds);
        Assert.False(status.PriorGenerationEligibility!.PostScanApply);
    }

    [Fact]
    public async Task Generation_CursorFailureDoesNotGrantBackfill()
    {
        var plugin = CreateFreshGenerationPlugin();
        var policy = Policy(plugin, [new Movie { Id = Guid.NewGuid() }]);
        var summary = new MetaTaggerRunSummary();
        var plan = await policy.PrepareLibraryAsync(plugin.Configuration, new() { PreviewOnly = false },
            explicitApply: true, GenerationSource.Configured, new(plugin.Configuration, DateTimeOffset.UtcNow),
            summary, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => plan!.StartAsync(cursorChanged: false,
            () => throw new IOException(), CancellationToken.None));

        Assert.Equal("None", summary.BackfillAuthorization);
        Assert.Empty(CreatePersistedPlugin().Configuration.Installation!.Generation!.AuthorizedItemTypes!);
    }

    [Fact]
    public async Task Generation_BaselineFileFailureLeavesNoConfigurationClaim()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid() };
        var policy = Policy(plugin, [movie]);
        Directory.CreateDirectory(Path.Combine(_directory, "meta-tagger-baseline.json"));

        await Assert.ThrowsAsync<IOException>(() => policy.CaptureAsync(plugin.Configuration,
            new MetaTaggerRunBudget(plugin.Configuration, DateTimeOffset.UtcNow), new(), CancellationToken.None));

        Assert.Null(CreatePersistedPlugin().Configuration.Installation!.Generation);
    }

    [Fact]
    public async Task Generation_CapturedBaseline_KeepsItemIdsOutOfTheSavedConfiguration()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };

        await CaptureAsync(plugin, [movie]);

        var configurationPath = Path.Combine(_directory, "configuration", "Jellyfin.Plugin.MetaTagger.xml");
        Assert.DoesNotContain(movie.Id.ToString("N"), await File.ReadAllTextAsync(configurationPath),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(movie.Id.ToString("N"),
            await File.ReadAllTextAsync(Path.Combine(_directory, "meta-tagger-baseline.json")),
            StringComparison.OrdinalIgnoreCase);
        var recorded = ((PluginConfiguration)new PersistedXmlSerializer()
            .DeserializeFromFile(typeof(PluginConfiguration), configurationPath)).Installation!.Generation!;
        Assert.True(recorded.BaselineComplete);
        Assert.Equal(1, recorded.BaselineItemCount);
        Assert.StartsWith("sha256:", recorded.BaselineChecksum);
        Assert.Equal("Complete", (await StatusAsync(CreatePersistedPlugin())).BaselineStatus);
    }

    [Fact]
    public async Task Generation_ConfigurationFromBeforeTheBaselineMoved_RecapturesInsteadOfFailing()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        await CaptureAsync(plugin, [movie]);
        await RecordBaselineItemIdsInConfigurationAsync(movie.Id);

        var restarted = CreatePersistedPlugin();
        await CaptureAsync(restarted, [movie]);
        var snapshot = await SnapshotAsync(restarted);

        // The baseline is recaptured from the current library, so the item stays held back.
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(movie, null));
        var recorded = restarted.Configuration.Installation!.Generation!;
        Assert.True(recorded.BaselineComplete);
        Assert.Equal(1, recorded.BaselineItemCount);
        Assert.StartsWith("sha256:", recorded.BaselineChecksum);
    }

    [Fact]
    public async Task Generation_ConfigurationFromBeforeTheBaselineMoved_KeepsMembershipOfAnAbsentItem()
    {
        var plugin = CreateFreshGenerationPlugin();
        var present = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var absent = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        var items = new List<BaseItem> { present, absent };
        await CaptureAsync(plugin, items);
        await RecordBaselineItemIdsInConfigurationAsync(present.Id, absent.Id);

        // The first run after the upgrade cannot see one of the items the baseline recorded,
        // as when a library location is offline while the recapture happens.
        var restarted = CreatePersistedPlugin();
        await CaptureAsync(restarted, [present]);

        // It comes back. It was in the library before the upgrade, so it is existing content
        // held back for explicit authorization, not a later addition to tag automatically.
        restarted = CreatePersistedPlugin();
        var snapshot = await SnapshotAsync(restarted);
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(present, null));
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(absent, null));
        var recordedAfter = restarted.Configuration.Installation!.Generation!;
        Assert.Equal(2, recordedAfter.BaselineItemCount);
        Assert.Null(recordedAfter.BaselineItemIds);
    }

    [Fact]
    public async Task Generation_TruncatedPersistedBaseline_BlocksGenerationWithoutPublishingPermission()
    {
        var plugin = CreateFreshGenerationPlugin();
        var first = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var second = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        var items = new List<BaseItem> { first, second };
        await CaptureAsync(plugin, items);

        // A later addition is normally eligible without any authorization. A baseline whose
        // stored item IDs no longer reproduce the recorded checksum must hold back even that.
        var added = new Movie { Id = Guid.NewGuid(), Genres = ["Horror"] };
        items.Add(added);
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "meta-tagger-baseline.json"), $"[\"{first.Id:N}\"]");
        var serializer = new PersistedXmlSerializer();
        var configurationPath = Path.Combine(_directory, "configuration", "Jellyfin.Plugin.MetaTagger.xml");
        GenerationState Recorded() => ((PluginConfiguration)serializer
            .DeserializeFromFile(typeof(PluginConfiguration), configurationPath)).Installation!.Generation!;
        var before = Recorded();

        var snapshot = await LibraryAsync(CreatePersistedPlugin(), items, new(), explicitApply: false);
        Assert.Equal(GenerationItemEligibility.AuthorizationUnavailable, snapshot!.Decide(first, null));
        Assert.Equal(GenerationItemEligibility.AuthorizationUnavailable, snapshot.Decide(second, null));
        Assert.Equal(GenerationItemEligibility.AuthorizationUnavailable, snapshot.Decide(added, null));
        // The run published no permission it could not account for.
        var after = Recorded();
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.BaselineChecksum, after.BaselineChecksum);
        Assert.Equal(before.BaselineItemCount, after.BaselineItemCount);
        Assert.Empty(after.AuthorizedItemTypes!);
    }

    [Fact]
    public async Task Generation_UnverifiableBaseline_ReportsThatItWithholdsGeneration()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var items = new List<BaseItem> { movie };
        await CaptureAsync(plugin, items);
        Assert.Equal("Complete", (await StatusAsync(CreatePersistedPlugin())).BaselineStatus);

        // The stored item IDs no longer reproduce the recorded checksum. The saved policy still
        // records a count and a checksum, so nothing about the configuration itself looks wrong.
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "meta-tagger-baseline.json"), $"[\"{Guid.NewGuid():N}\"]");
        var reopened = CreatePersistedPlugin();
        var status = await StatusAsync(reopened);
        var summary = new MetaTaggerRunSummary();
        var snapshot = await LibraryAsync(reopened, items, summary, explicitApply: false);

        // The run withholds every item, so neither surface may report a baseline to act on.
        Assert.Equal(GenerationItemEligibility.AuthorizationUnavailable, snapshot!.Decide(movie, null));
        Assert.Equal("AuthorizationUnavailable", status.Status);
        Assert.Equal("Unavailable", status.BaselineStatus);
        Assert.Null(status.BaselineItemCount);
        Assert.Equal("Unavailable", summary.BaselineStatus);
        Assert.Null(summary.BaselineItemCount);
    }

    [Fact]
    public async Task Generation_RecoveryOfIncompleteBaseline_KeepsPreviouslyKnownMembership()
    {
        var plugin = CreateFreshGenerationPlugin();
        var known = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var current = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        await CaptureAsync(plugin, [known, current]);
        var serializer = new PersistedXmlSerializer();
        var path = Path.Combine(_directory, "configuration", "Jellyfin.Plugin.MetaTagger.xml");
        var saved = (PluginConfiguration)serializer.DeserializeFromFile(typeof(PluginConfiguration), path);
        saved.Installation!.Generation!.BaselineComplete = false;
        serializer.SerializeToFile(saved, path);

        plugin = CreatePersistedPlugin();
        await CaptureAsync(plugin, [current]);
        var snapshot = await SnapshotAsync(CreatePersistedPlugin());
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(known, null));
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot.Decide(current, null));
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("authorization")]
    public async Task Generation_FailedPersistence_DoesNotPublishPermissionAfterRestart(string phase)
    {
        var serializer = new PersistedXmlSerializer();
        var plugin = CreateFreshGenerationPlugin(serializer);
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["manual:keep", "Favorites"] };
        if (phase == "authorization") { await CaptureAsync(plugin, [movie]); }
        serializer.FailWrites = true;
        await Assert.ThrowsAsync<IOException>(() => LibraryAsync(plugin, [movie], new(), explicitApply: true));
        serializer.FailWrites = false;
        var status = await StatusAsync(plugin);
        Assert.Equal(phase == "baseline" ? "NotCaptured" : "Complete", status.BaselineStatus);
        Assert.Empty(status.AuthorizedItemTypes);

        plugin = CreatePersistedPlugin();
        var snapshot = await LibraryAsync(plugin, [movie], new(), explicitApply: false);
        Assert.Equal(GenerationItemEligibility.BackfillRequired, snapshot!.Decide(movie, null));
        Assert.Empty((await StatusAsync(plugin)).AuthorizedItemTypes);
    }

    // Rewrites the saved policy the way a build from before the relocation recorded it: the
    // item IDs in the configuration, no checksum, and nothing stored beside the ledger.
    private async Task RecordBaselineItemIdsInConfigurationAsync(params Guid[] itemIds)
    {
        var configurationPath = Path.Combine(_directory, "configuration", "Jellyfin.Plugin.MetaTagger.xml");
        var saved = await File.ReadAllTextAsync(configurationPath);
        var checksum = saved[saved.IndexOf("<BaselineChecksum>", StringComparison.Ordinal)..
            (saved.IndexOf("</BaselineChecksum>", StringComparison.Ordinal) + "</BaselineChecksum>".Length)];
        var elements = string.Concat(itemIds.Select(itemId => $"<string>{itemId:N}</string>"));
        await File.WriteAllTextAsync(configurationPath,
            saved.Replace(checksum, $"<BaselineItemIds>{elements}</BaselineItemIds>", StringComparison.Ordinal));
        File.Delete(Path.Combine(_directory, "meta-tagger-baseline.json"));
    }

    private GenerationPolicy Policy(Plugin plugin, IReadOnlyList<BaseItem> items)
        => new(new MetaTaggerStateStore(_directory), plugin.SaveGenerationState, () => items, new MetaTaggerClock());

    private Task CaptureAsync(Plugin plugin, IReadOnlyList<BaseItem> items)
        => Policy(plugin, items).CaptureAsync(plugin.Configuration, new(plugin.Configuration, DateTimeOffset.UtcNow),
            new(), CancellationToken.None);

    private Task<MetaTaggerGenerationStatus> StatusAsync(Plugin plugin)
        => Policy(plugin, []).StatusAsync(plugin.Configuration.Installation, CancellationToken.None);

    private Task<GenerationPolicy.Snapshot> SnapshotAsync(Plugin plugin, GenerationSource source = GenerationSource.Configured)
        => GenerationPolicy.LoadAsync(new MetaTaggerStateStore(_directory), plugin.Configuration.Installation,
            CancellationToken.None, source);

    private async Task<GenerationPolicy.Snapshot?> LibraryAsync(Plugin plugin, IReadOnlyList<BaseItem> items,
        MetaTaggerRunSummary summary, bool explicitApply, MetaTaggerRunOptions? options = null,
        GenerationSource source = GenerationSource.Configured)
    {
        var config = plugin.Configuration;
        var plan = await Policy(plugin, items).PrepareLibraryAsync(config, options ?? new() { PreviewOnly = false },
            explicitApply, source, new(config, DateTimeOffset.UtcNow), summary, CancellationToken.None);
        return plan is null ? null : await plan.StartAsync(false, () => Task.CompletedTask, CancellationToken.None);
    }
}
