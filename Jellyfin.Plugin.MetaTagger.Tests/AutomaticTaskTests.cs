using System.Text.Json.Nodes;
using Jellyfin.Plugin.MetaTagger;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Fact]
    public void ScheduledTasks_UseMetaTaggerCategoryAndPreserveKeysAndDefaultTriggers()
    {
        var runner = CreateRunner(new InMemoryMetaTaggerHost(ConfigurationWithNoItemTypes()));
        MetaTaggerScheduledTaskBase[] tasks = [new ScheduledTagTask(runner), new PreviewMetadataTagTask(runner),
            new ApplyMetadataTagTask(runner), new ForceFullMetadataTagScanTask(runner), new RebuildMetadataTagLedgerTask(runner)];
        Assert.Equal(["MetaTaggerGenerateTags", "MetaTaggerPreviewTags", "MetaTaggerApplyTags", "MetaTaggerForceFullScan", "MetaTaggerRebuildLedger"],
            tasks.Select(task => task.Key));
        Assert.All(tasks, task => Assert.Equal("Meta Tagger", task.Category));
        var daily = Assert.Single(tasks[0].GetDefaultTriggers());
        Assert.Equal(MediaBrowser.Model.Tasks.TaskTriggerInfoType.IntervalTrigger, daily.Type);
        Assert.Equal(TimeSpan.FromDays(1).Ticks, daily.IntervalTicks);
        Assert.All(tasks.Skip(1), task => Assert.Empty(task.GetDefaultTriggers()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticFreshDefaults_ExcludeBaselineAndApplyLaterAdditions(bool postScan)
    {
        var plugin = CreatePersistedPlugin();
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["manual:keep"] };
        var items = new List<BaseItem> { existing };
        var clock = new ItemApprovalClock();
        var store = new MetaTaggerStateStore(_directory);
        async Task Run()
        {
            var runner = CreateRunner(new PersistedConfigurationHost(plugin, items), store, clock);
            if (postScan) { await new LibraryPostScanTask(runner, store, clock).Run(new NoOpProgress(), CancellationToken.None); }
            else { await new ScheduledTagTask(runner).ExecuteAsync(new NoOpProgress(), CancellationToken.None); }
        }

        await Run();
        plugin = CreatePersistedPlugin();
        Assert.True(plugin.Configuration.Installation!.Generation!.BaselineComplete);
        Assert.Equal(["manual:keep"], existing.Tags);
        var added = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        items.Add(added);
        clock.UtcNow += TimeSpan.FromMinutes(30);
        await Run();

        Assert.Equal(["manual:keep"], existing.Tags);
        Assert.Contains("meta:genre:comedy", added.Tags);
        Assert.False((await store.LoadSummaryAsync(CancellationToken.None))!.PreviewOnly);
    }

    [Fact]
    public async Task PostScanCooldown_RetainsExplicitSkipWithoutExtendingCooldownOrChangingTags()
    {
        var plugin = CreatePersistedPlugin();
        var clock = new ItemApprovalClock();
        var store = new MetaTaggerStateStore(_directory);
        var items = new List<BaseItem> { new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] } };
        var runner = CreateRunner(new PersistedConfigurationHost(plugin, items), store, clock);
        var task = new LibraryPostScanTask(runner, store, clock);
        await task.Run(new NoOpProgress(), CancellationToken.None);
        var completed = await store.LoadSummaryAsync(CancellationToken.None);
        var added = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        items.Add(added);
        clock.UtcNow += TimeSpan.FromMinutes(10);
        await task.Run(new NoOpProgress(), CancellationToken.None);

        var skip = (await new MetaTaggerStateStore(_directory).LoadRunsAsync(CancellationToken.None))[0];
        Assert.Equal("Skipped: cooldown", skip.Outcome);
        Assert.Equal("PostScan", skip.Invocation);
        Assert.Equal("Automatic run", skip.Operation);
        Assert.Equal(0, skip.Summary.ItemsScanned);
        Assert.Equal(0, skip.Summary.WritesApplied);
        Assert.Equal(completed!.RunId, (await store.LoadSummaryAsync(CancellationToken.None))!.RunId);
        Assert.Empty(added.Tags);

        clock.UtcNow += TimeSpan.FromMinutes(20);
        await task.Run(new NoOpProgress(), CancellationToken.None);
        Assert.Contains("meta:genre:comedy", added.Tags);
        Assert.Equal("Completed", (await store.LoadRunsAsync(CancellationToken.None))[0].Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_StaysOnUntilApplyLetsTheDailyTaskRecordTheWaitingTag(bool previewOnly)
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(new PluginConfiguration { PreviewOnly = previewOnly });
        var host = new PersistedConfigurationHost(plugin, [existing]);

        await RunDailyTaskAsync(host);

        Assert.True(CreatePersistedPlugin().Configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await RecordedTagsAsync(existing));

        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:drama", "meta:genre:old"], await RecordedTagsAsync(existing));
        Assert.False(CreatePersistedPlugin().Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(true, "META:Genre:Old")]
    [InlineData(false, "Favorite")]
    [InlineData(false, "meta:manual:keep")]
    [InlineData(false, "meta:genre:old", "meta:manual:tagger:skip")]
    [InlineData(false, "meta:genre:old", "meta:manual:tagger:lock")]
    public async Task NextRunClaim_WaitsOnlyForTagsItCanRecord(bool staysOn, params string[] tags)
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = tags };
        // Manual tags can share the generated prefix.
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(
            new PluginConfiguration { PreviewOnly = false, ManualTagPrefix = "meta:manual" });

        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, [existing]));

        Assert.Equal(staysOn, plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(true, new MetadataField[0])]
    [InlineData(false, new[] { MetadataField.Tags })]
    public async Task NextRunClaim_DoesNotWaitForALockedItem(bool itemLocked, MetadataField[] lockedFields)
    {
        var existing = new Movie
        {
            Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"], IsLocked = itemLocked, LockedFields = lockedFields
        };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(new PluginConfiguration { PreviewOnly = false });

        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, [existing]));

        Assert.False(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_StaysOnWhenAnEarlierRunOfTheCycleSkippedTheItem(bool applyItemBetweenRuns)
    {
        // The queue is in item ID order, so the first run skips the existing item and the second completes the cycle.
        var existing = new Movie { Id = new Guid(1, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var last = new Movie { Id = new Guid(2, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(
            new PluginConfiguration { PreviewOnly = false, MaxItemsPerRun = 1 });
        var host = new PersistedConfigurationHost(plugin, [existing, last]);
        await RunDailyTaskAsync(host);
        Assert.Equal(1, (await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None))!.ItemsRemaining);
        if (applyItemBetweenRuns) { await CreateRunner(host).ApplyItemAsync(existing.Id, CancellationToken.None); }

        await RunDailyTaskAsync(host);

        Assert.Equal(0, (await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None))!.ItemsRemaining);
        Assert.DoesNotContain("meta:genre:old", await RecordedTagsAsync(existing));
        Assert.True(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);

        // The next cycle records the tag only when the item no longer waits.
        await RunDailyTaskAsync(host);
        await RunDailyTaskAsync(host);

        Assert.Equal(applyItemBetweenRuns, (await RecordedTagsAsync(existing)).Contains("meta:genre:old"));
        Assert.Equal(!applyItemBetweenRuns, plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnAloneWhenTheRunAlsoRechecksAllItems()
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(
            new PluginConfiguration { PreviewOnly = false, ForceFullScanOnNextRun = true });

        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, [existing]));

        Assert.False(plugin.Configuration.ForceFullScanOnNextRun);
        Assert.True(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_ClearsWhenARecordRebuildRecordsTheWaitingItem()
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(
            new PluginConfiguration { PreviewOnly = false, RebuildTrackingLedgerOnNextRun = true });

        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, [existing]));

        Assert.Equal(["meta:genre:old"], await RecordedTagsAsync(existing));
        Assert.False(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenTheLibraryBaselineCannotBeVerified()
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["Favorite"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(new PluginConfiguration { PreviewOnly = false });
        var host = new PersistedConfigurationHost(plugin, [existing]);
        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        existing.Tags = ["meta:genre:old"];
        File.Delete(Path.Combine(_directory, "meta-tagger-baseline.json"));

        await RunDailyTaskAsync(host);

        Assert.DoesNotContain("meta:genre:old", await RecordedTagsAsync(existing));
        Assert.True(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_StaysOnForAnItemUnlockedAfterTheLibraryWasListed(bool previewOnly)
    {
        var listed = new Movie { Id = Guid.NewGuid(), Tags = ["meta:genre:old"], IsLocked = true };
        var current = new Movie { Id = listed.Id, Tags = ["meta:genre:old"] };
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.PreviewOnly = previewOnly;
        var host = new InMemoryMetaTaggerHost(configuration, [listed]) { CurrentItems = [current] };

        await new ScheduledTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);

        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_DoesNotWaitForAnItemLockedAfterTheLibraryWasListed()
    {
        var listed = new Movie { Id = Guid.NewGuid(), Tags = ["meta:genre:old"] };
        var current = new Movie { Id = listed.Id, Tags = ["meta:genre:old"], IsLocked = true };
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        var host = new InMemoryMetaTaggerHost(configuration, [listed]) { CurrentItems = [current] };

        await new ScheduledTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task NextRunClaim_ClearsOnceTheCycleReachesAnItemAppliedOnItsOwn(bool lookupFails, int maxItemsPerRun)
    {
        var id = new Guid(1, 0, 0, new byte[8]);
        var listed = new Movie { Id = id, Tags = ["meta:genre:old"] };
        var current = new Movie { Id = id, Tags = ["meta:genre:old"] };
        var last = new Movie { Id = new Guid(2, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.StaleTagMode = StaleTagMode.Remove;
        configuration.EnableAudioLanguages = true;
        var host = new InMemoryMetaTaggerHost(configuration, [listed, last]) { CurrentItems = [current, last] };
        await CreateRunner(host).ApplyItemAsync(id, CancellationToken.None);
        configuration.MaxItemsPerRun = maxItemsPerRun;
        host.StreamLookup = _ => lookupFails ? throw new IOException("Injected lookup failure.") : [];
        var daily = new ScheduledTagTask(CreateRunner(host));

        await daily.ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        // A matching tag entered by hand after the cycle reached the item must survive later runs.
        host.StreamLookup = _ => [];
        current.Tags = ["meta:genre:hand-entered"];
        listed.Tags = ["meta:genre:hand-entered"];
        await daily.ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        await daily.ExecuteAsync(new NoOpProgress(), CancellationToken.None);

        Assert.Equal(["meta:genre:hand-entered"], current.Tags);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenAWaitingItemFailsInPreview()
    {
        var existing = new Movie { Id = Guid.NewGuid(), Tags = ["meta:genre:old"] };
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.PreviewOnly = true;
        configuration.EnableAudioLanguages = true;
        var host = new InMemoryMetaTaggerHost(configuration, [existing])
        {
            StreamLookup = _ => throw new IOException("Injected lookup failure.")
        };

        await new ScheduledTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);

        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData("saved by version 0.2.0")]
    [InlineData("started under Every library run")]
    public async Task NextRunClaim_StaysOnAfterResumingACycleItDidNotStart(string cursor)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        configuration.ClaimExistingGeneratedTagsForCleanup = cursor == "started under Every library run";
        configuration.ClaimExistingGeneratedTagsOnNextRun = !configuration.ClaimExistingGeneratedTagsForCleanup;
        await RunDailyTaskAsync(host);
        if (cursor == "saved by version 0.2.0") { await KeepOnlyVersion020CursorFieldsAsync(); }
        configuration.ClaimExistingGeneratedTagsForCleanup = false;
        configuration.ClaimExistingGeneratedTagsOnNextRun = true;

        configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);

        Assert.Equal(0, (await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None))!.ItemsRemaining);
        Assert.Empty(await RecordedTagsAsync(waiting));
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenAVersion020CycleLostAQueuedItem()
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        var deleted = new Movie { Id = new Guid(3, 0, 0, new byte[8]) };
        await RunDailyTaskAsync(new InMemoryMetaTaggerHost(configuration, [.. host.CurrentItems, deleted]));
        await KeepOnlyVersion020CursorFieldsAsync();

        await RunDailyTaskAsync(host);

        Assert.Equal(0, (await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None))!.ItemsRemaining);
        Assert.Empty(await RecordedTagsAsync(waiting));
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    // The cycle removes the tag, removes the item's last tag, or records a tag without changing the item.
    [Theory]
    [InlineData(false, "Drama", "meta:genre:old")]
    [InlineData(false, null, "meta:genre:old")]
    [InlineData(false, "Drama", "meta:genre:drama")]
    [InlineData(true, "Drama", "meta:genre:old")]
    [InlineData(true, null, "meta:genre:old")]
    [InlineData(true, "Drama", "meta:genre:drama")]
    public async Task NextRunClaim_KeepsATagEnteredAfterAVersion020CycleRecordedTheItem(bool baselineLost, string? genre, string tag)
    {
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        item.Genres = genre is null ? [] : [genre];
        item.Tags = [tag];
        await CreateRunner(host).ApplyItemAsync(item.Id, CancellationToken.None);
        await RunDailyTaskAsync(host);
        string[] kept = genre is null ? [] : ["meta:genre:drama"];
        Assert.Equal(kept, item.Tags);
        await KeepOnlyVersion020CursorFieldsAsync();
        // A person may enter the same tag again.
        item.Tags = [.. kept, "meta:genre:old"];
        var baseline = Path.Combine(_directory, "meta-tagger-baseline.json");
        if (baselineLost) { File.Move(baseline, baseline + ".lost"); }

        await RunDailyTaskAsync(host);
        if (baselineLost) { File.Move(baseline + ".lost", baseline); }
        await RunDailyTaskAsync(host);

        Assert.Equal([.. kept, "meta:genre:old"], item.Tags);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_ClearsAfterAVersion020CycleRemovedTheLastTagOfAnItemThePluginManaged()
    {
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        item.Genres = [];
        var records = new MetaTaggerState();
        records.Items[item.Id.ToString("N")] = new MetaTaggerStateItem
        {
            ItemId = item.Id.ToString("N"), ItemType = "Movie", LastAppliedTags = ["meta:genre:old"], LastWriteUtc = DateTimeOffset.UtcNow
        };
        await new MetaTaggerStateStore(_directory).SaveAsync(records, CancellationToken.None);
        await RunDailyTaskAsync(host);
        Assert.Empty(item.Tags);
        await KeepOnlyVersion020CursorFieldsAsync();
        item.Tags = ["meta:genre:hand-entered"];

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["meta:genre:hand-entered"], item.Tags);
    }

    [Fact]
    public async Task NextRunClaim_ClearsWhenAnotherRunRecordedAnItemThatAVersion020CycleSkipped()
    {
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        // The settings saved before the upgrade let post-scan runs apply tags to existing items, but not the daily task.
        configuration.Installation!.PriorGenerationEligibility = new GenerationEligibility
        {
            IncludedItemTypes = ["Movie"], ConfiguredApply = false, ApplyTask = false, PostScanApply = true
        };
        item.Tags = ["meta:genre:drama"];
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).RunLibraryAsync(RunRequest.PostScan, new NoOpProgress(), CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], await RecordedTagsAsync(item));
        item.Tags = ["meta:genre:drama", "meta:genre:hand-entered"];

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenAnItemPassedByAVersion020CycleGotARecord(bool previewOnly)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        configuration.PreviewOnly = previewOnly;
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None);

        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:drama"], await RecordedTagsAsync(waiting));
        Assert.Contains("meta:genre:old", waiting.Tags);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());

        // Doing what the run result says records the tag, and removes it when outdated tags are set to be removed.
        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        configuration.ClaimExistingGeneratedTagsOnNextRun = true;
        configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);

        Assert.Equal(previewOnly, (await RecordedTagsAsync(waiting)).Contains("meta:genre:old"));
        Assert.Equal(previewOnly, waiting.Tags.Contains("meta:genre:old"));
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_ClearsWhenAVersion020CycleFailedOnAnItemItCouldTag()
    {
        var (configuration, host, _) = SplitCycleWithAWaitingItem();
        configuration.Installation!.PriorGenerationEligibility = new GenerationEligibility
        {
            IncludedItemTypes = ["Movie"], ConfiguredApply = true, ApplyTask = true, PostScanApply = true
        };
        host.BeforeLookup = _ => throw new IOException("Injected lookup failure.");
        await RunDailyTaskAsync(host);
        host.BeforeLookup = null;
        await KeepOnlyVersion020CursorFieldsAsync();

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());
    }

    [Fact]
    public async Task NextRunClaim_DoesNotDoubtAnItemThatTheUpgradedCycleRecordedItself()
    {
        var (configuration, host, _) = SplitCycleWithAWaitingItem();
        var protectedItem = host.CurrentItems[1];
        // The queue is in item ID order: 0.2.0 passes the protected item, and the upgraded cycle records the other one.
        var recorded = new Movie { Id = new Guid(3, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        host = new InMemoryMetaTaggerHost(configuration, [protectedItem, recorded, new Movie { Id = new Guid(4, 0, 0, new byte[8]), IsLocked = true }]);
        await CreateRunner(host).ApplyItemAsync(recorded.Id, CancellationToken.None);
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await RunDailyTaskAsync(host);
        Assert.Equal(["meta:genre:drama"], recorded.Tags);
        recorded.Tags = ["meta:genre:drama", "meta:genre:hand-entered"];

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData("missing", 1)]
    [InlineData("unreadable", 1)]
    [InlineData("never saved", 3)]
    [InlineData("saved only at the start", 3)]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenRunHistoryCannotShowTheRun(string history, int listedRuns)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None);
        var index = Path.Combine(_directory, "run-history.json");
        if (history == "unreadable") { await File.WriteAllTextAsync(index, "{"); }
        var refused = new RefusedHistoryIndex(history switch { "never saved" => 0, "saved only at the start" => 1, _ => int.MaxValue });

        await new ScheduledTagTask(CreateRunner(host, new MetaTaggerStateStore(_directory, refused)))
            .ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        if (history == "missing") { File.Delete(index); }

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Contains("meta:genre:old", waiting.Tags);
        var runs = await Dashboard().GetRunsAsync(CancellationToken.None);
        Assert.Equal(listedRuns, runs.Count);
        Assert.Equal(["EarlierTagsUnverified"], runs[0].Guidance);
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstInReviewWhenRunHistoryIsUnreadable()
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        configuration.PreviewOnly = true;
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_directory, "run-history.json"), "{");

        await RunDailyTaskAsync(host);

        Assert.Equal(["EarlierTagsUnverified"], (await Dashboard().GetLatestPreviewAsync(CancellationToken.None)).Run!.Guidance);
    }

    [Fact]
    public async Task RunHistory_ListsRunsWhenTheSavedSummaryIsUnreadable()
    {
        var (_, host, _) = SplitCycleWithAWaitingItem();
        await RunDailyTaskAsync(host);
        await File.WriteAllTextAsync(Path.Combine(_directory, "last-run-summary.json"), "{");

        Assert.Single(await Dashboard().GetRunsAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("item locked", false)]
    [InlineData("skip tag added", false)]
    [InlineData("tag removed", false)]
    [InlineData("tag entered after the upgrade", false)]
    [InlineData("another item waits", true)]
    public async Task NextRunClaim_DoesNotSayToRunApplyFirstWhenNoUnprovenTagIsLeftBehind(string change, bool staysOn)
    {
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        var last = new Movie { Id = new Guid(3, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        host = new InMemoryMetaTaggerHost(configuration, [.. host.CurrentItems, last]);
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(item.Id, CancellationToken.None);
        var tags = item.Tags;
        if (change == "tag entered after the upgrade") { item.Tags = ["meta:genre:drama"]; }
        await RunDailyTaskAsync(host);
        item.Tags = tags;
        item.IsLocked = change == "item locked";
        if (change == "skip tag added") { item.Tags = [.. item.Tags, "manual:tagger:skip"]; }
        if (change == "tag removed") { item.Tags = ["meta:genre:drama"]; }
        if (change == "another item waits") { last.Tags = ["meta:genre:older"]; }

        await RunDailyTaskAsync(host);

        Assert.Equal(staysOn, configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    // The run lists its items once. A person can change an item before the last check.
    [Theory]
    [InlineData("lock removed", false, true)]
    [InlineData("lock removed", true, true)]
    [InlineData("skip tag removed", false, true)]
    [InlineData("skip tag removed", true, true)]
    [InlineData("lock added", false, false)]
    [InlineData("skip tag added", false, false)]
    [InlineData("tag removed", false, false)]
    [InlineData("item deleted", false, false)]
    public async Task NextRunClaim_SaysToRunApplyFirstByTheItemAsItIsWhenTheCycleEnds(string change, bool previewOnly, bool says)
    {
        var (configuration, host, item) = await UpgradedCycleThatPassedARecordedItemAsync(previewOnly);
        var listed = new Movie { Id = item.Id, Genres = item.Genres, Tags = item.Tags, IsLocked = change == "lock removed" };
        if (change == "skip tag removed") { listed.Tags = [.. item.Tags, "manual:tagger:skip"]; }
        item.IsLocked = change == "lock added";
        if (change == "skip tag added") { item.Tags = [.. item.Tags, "manual:tagger:skip"]; }
        if (change == "tag removed") { item.Tags = ["meta:genre:drama"]; }
        var last = host.CurrentItems[1];
        host = new InMemoryMetaTaggerHost(configuration, [listed, last]) { CurrentItems = change == "item deleted" ? [last] : [item, last] };

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(says ? ["EarlierTagsUnverified"] : [], await LatestGuidanceAsync());
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenTheLastCheckCannotReadTheItem()
    {
        var (configuration, host, item) = await UpgradedCycleThatPassedARecordedItemAsync();
        host.BeforeLookup = id => { if (id == item.Id) { throw new IOException("Injected lookup failure."); } };

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["PartialFailure", "EarlierTagsUnverified"], await LatestGuidanceAsync());
        var store = new MetaTaggerStateStore(_directory);
        var run = await store.LoadRunAsync((await store.LoadRunsAsync(CancellationToken.None))[0].RunId, CancellationToken.None);
        var failed = Assert.Single(run!.Items, row => row.Outcome == "Failed");
        Assert.Equal(item.Id.ToString("N"), failed.ItemId);
        Assert.DoesNotContain("stays on", failed.Reason);
    }

    [Fact]
    public async Task NextRunClaim_StopsReadingUncertainItemsOnceOneNeedsApplyFirst()
    {
        var (configuration, host, first) = SplitCycleWithAWaitingItem();
        configuration.MaxItemsPerRun = 2;
        var second = new Movie { Id = new Guid(3, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var last = new Movie { Id = new Guid(4, 0, 0, new byte[8]), IsLocked = true };
        host = new InMemoryMetaTaggerHost(configuration, [first, second, last]);
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(first.Id, CancellationToken.None);
        await CreateRunner(host).ApplyItemAsync(second.Id, CancellationToken.None);
        var read = new List<Guid>();
        host.BeforeLookup = read.Add;

        await RunDailyTaskAsync(host);

        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());
        Assert.Equal([last.Id, first.Id], read);
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstInTheNextRunWhenTheLastCheckRanOutOfTime()
    {
        var (configuration, host, item) = await UpgradedCycleThatPassedARecordedItemAsync();
        configuration.MaxRunMinutes = 1;
        var clock = new ItemApprovalClock();
        host.BeforeLookup = _ => clock.UtcNow += TimeSpan.FromMinutes(1);
        await CreateRunner(host, clock: clock).RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);
        host.BeforeLookup = null;
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Contains("meta:genre:old", item.Tags);
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("skip tag")]
    public async Task NextRunClaim_StaysOnWhenProtectionIsRemovedAfterTheCyclePassedTheItem(string protection)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        waiting.IsLocked = protection == "lock";
        if (protection == "skip tag") { waiting.Tags = ["meta:genre:old", "manual:tagger:skip"]; }
        await RunDailyTaskAsync(host);
        waiting.IsLocked = false;
        waiting.Tags = ["meta:genre:old"];

        await RunDailyTaskAsync(host);

        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenAnEveryLibraryRunPassedTheItemInItsCycle()
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.MaxItemsPerRun = 1;
        var first = new Movie { Id = new Guid(1, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        var waiting = new Movie { Id = new Guid(2, 0, 0, new byte[8]), Tags = ["meta:genre:old"] };
        var last = new Movie { Id = new Guid(3, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        var host = new InMemoryMetaTaggerHost(configuration, [first, waiting, last]);
        await RunDailyTaskAsync(host);
        configuration.ClaimExistingGeneratedTagsOnNextRun = false;
        configuration.ClaimExistingGeneratedTagsForCleanup = true;
        await RunDailyTaskAsync(host);
        configuration.ClaimExistingGeneratedTagsForCleanup = false;
        configuration.ClaimExistingGeneratedTagsOnNextRun = true;

        await RunDailyTaskAsync(host);

        Assert.Equal(0, (await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None))!.ItemsRemaining);
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_ClearsAndKeepsALaterTagWhenItemApplyRecordedTheWaitingTag(bool enteredBeforeTheCycleEnds)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        waiting.Tags = ["meta:genre:drama"];
        await RunDailyTaskAsync(host);
        await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None);
        if (enteredBeforeTheCycleEnds) { waiting.Tags = ["meta:genre:drama", "meta:genre:hand-entered"]; }
        // The records already show that nothing waits, so the run does not read the item again.
        host.BeforeLookup = id => { if (id == waiting.Id) { throw new IOException("Injected lookup failure."); } };

        await RunDailyTaskAsync(host);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        host.BeforeLookup = null;
        waiting.Tags = ["meta:genre:drama", "meta:genre:hand-entered"];
        configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["meta:genre:drama", "meta:genre:hand-entered"], waiting.Tags);
    }

    [Theory]
    [InlineData("tag removed")]
    [InlineData("tag replaced")]
    [InlineData("item locked")]
    [InlineData("skip tag added")]
    [InlineData("item deleted")]
    public async Task NextRunClaim_ClearsWhenTheWaitingTagNoLongerWaitsAtTheEndOfTheCycle(string change)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        await RunDailyTaskAsync(host);
        waiting.Tags = change switch
        {
            "tag removed" => ["Favorite"],
            "tag replaced" => ["meta:genre:hand-entered"],
            "skip tag added" => ["meta:genre:old", "manual:tagger:skip"],
            _ => waiting.Tags
        };
        waiting.IsLocked = change == "item locked";
        host.CurrentItems = host.CurrentItems.Where(item => item != waiting || change != "item deleted").ToArray();

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    // Lookups 1 and 2 visit the queue. Lookup 3 checks the waiting item again when the cycle ends.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task NextRunClaim_StaysOnAndTheRunCompletesWhenTheWaitingItemCannotBeRead(int failedLookup)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        configuration.MaxItemsPerRun = 0;
        var lookups = 0;
        host.BeforeLookup = _ => { if (++lookups == failedLookup) { throw new IOException("Injected lookup failure."); } };

        await RunDailyTaskAsync(host);

        var store = new MetaTaggerStateStore(_directory);
        var summary = (await store.LoadSummaryAsync(CancellationToken.None))!;
        Assert.Equal(("Partial failure", 1, 2, 0), (summary.Outcome, summary.Failures, summary.ItemsScanned, summary.ItemsRemaining));
        var run = await store.LoadRunAsync(Assert.Single(await store.LoadRunsAsync(CancellationToken.None)).RunId, CancellationToken.None);
        var failed = Assert.Single(run!.Items, item => item.Outcome == "Failed");
        Assert.Equal(waiting.Id.ToString("N"), failed.ItemId);
        Assert.Equal(failedLookup == 3, failed.Reason!.Contains("Next scheduled run stays on.", StringComparison.Ordinal));
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("time limit")]
    public async Task NextRunClaim_FinishesAnInterruptedLastCheckWithoutRepeatingTheCycle(string interruption)
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.StaleTagMode = StaleTagMode.Remove;
        configuration.MaxRunMinutes = 1;
        configuration.ForceFullScanOnNextRun = true;
        var recorded = new Movie { Id = new Guid(1, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        Movie[] waiting = [.. Enumerable.Range(2, 3).Select(id => new Movie { Id = new Guid(id, 0, 0, new byte[8]), Tags = ["meta:genre:old"] })];
        var host = new InMemoryMetaTaggerHost(configuration, [recorded, .. waiting]);
        await CreateRunner(host).ApplyItemAsync(recorded.Id, CancellationToken.None);
        var clock = new ItemApprovalClock();
        using var cancellation = new CancellationTokenSource();
        var lookups = 0;
        host.BeforeLookup = _ =>
        {
            if (++lookups != 5) { return; }
            foreach (var item in waiting) { item.IsLocked = true; }
            if (interruption == "cancelled") { cancellation.Cancel(); }
            else { clock.UtcNow += TimeSpan.FromMinutes(1); }
        };
        var run = CreateRunner(host, clock: clock).RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), cancellation.Token);

        if (interruption == "cancelled") { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run); }
        else
        {
            var summary = await run;
            Assert.Equal(("Budget limited", "max-run-minutes", 0), (summary.Outcome, summary.BudgetLimitReason, summary.ItemsRemaining));
        }
        Assert.Equal(5, lookups);
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.True(configuration.ForceFullScanOnNextRun);

        recorded.Tags = ["meta:genre:drama", "meta:genre:hand-entered"];
        await RunDailyTaskAsync(host);
        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:drama", "meta:genre:hand-entered"], recorded.Tags);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.False(configuration.ForceFullScanOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenTheBaselineIsRepairedAfterTheCyclePassedTheItem()
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        configuration.MaxItemsPerRun = 0;
        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        configuration.MaxItemsPerRun = 1;
        var baseline = Path.Combine(_directory, "meta-tagger-baseline.json");
        File.Move(baseline, baseline + ".lost");
        await RunDailyTaskAsync(host);
        File.Move(baseline + ".lost", baseline);

        await RunDailyTaskAsync(host);

        Assert.DoesNotContain("meta:genre:old", await RecordedTagsAsync(waiting));
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenTheServerStopsAfterTheCyclePassedTheWaitingItem()
    {
        var (plugin, items) = await CreateLibraryWithAWaitingItemAndTwoAdditionsAsync();
        using var stop = new CancellationTokenSource();
        var stopping = new PersistedConfigurationHost(plugin, items) { AfterWrite = stop.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ScheduledTagTask(CreateRunner(stopping)).ExecuteAsync(new NoOpProgress(), stop.Token));
        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, items));

        await AssertCycleCompletedWithNextOnAsync(plugin, itemsScanned: 1);
    }

    [Fact]
    public async Task NextRunClaim_StaysOnWhenACheckpointAfterTheWaitingItemIsRefused()
    {
        var (plugin, items) = await CreateLibraryWithAWaitingItemAndTwoAdditionsAsync();
        var host = new PersistedConfigurationHost(plugin, items);

        await Assert.ThrowsAsync<IOException>(() => new ScheduledTagTask(CreateRunner(host, FailingStore(StoreOperation.Append)))
            .ExecuteAsync(new NoOpProgress(), CancellationToken.None));
        await RunDailyTaskAsync(host);

        await AssertCycleCompletedWithNextOnAsync(plugin, itemsScanned: 3);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    public async Task NextRunClaim_StaysOnWhenSavingAPartialCycleFails(bool landed, int itemsLeft)
    {
        var (plugin, items) = await CreateLibraryWithAWaitingItemAndTwoAdditionsAsync();
        var host = new PersistedConfigurationHost(plugin, items);
        var store = new MetaTaggerStateStore(_directory, new InterruptedSecondLedgerSave(landed));
        plugin.Configuration.MaxItemsPerRun = 1;

        await Assert.ThrowsAsync<IOException>(() =>
            new ScheduledTagTask(CreateRunner(host, store)).ExecuteAsync(new NoOpProgress(), CancellationToken.None));
        plugin.Configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);

        await AssertCycleCompletedWithNextOnAsync(plugin, itemsLeft);
    }

    private async Task AssertCycleCompletedWithNextOnAsync(Plugin plugin, int itemsScanned)
    {
        var summary = await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None);
        Assert.Equal((itemsScanned, 0), (summary!.ItemsScanned, summary.ItemsRemaining));
        Assert.True(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    // The queue is in item ID order: the waiting item, then two later additions the daily task may tag.
    private async Task<(Plugin Plugin, List<BaseItem> Items)> CreateLibraryWithAWaitingItemAndTwoAdditionsAsync()
    {
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(new PluginConfiguration { PreviewOnly = false });
        var items = new List<BaseItem>
        {
            new Movie { Id = new Guid(1, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] }
        };
        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, items));
        items.Add(new Movie { Id = new Guid(2, 0, 0, new byte[8]), Genres = ["Comedy"] });
        items.Add(new Movie { Id = new Guid(3, 0, 0, new byte[8]), Genres = ["Comedy"] });
        return (plugin, items);
    }

    // A run saves the ledger when its cycle starts and again when the run ends.
    private sealed class InterruptedSecondLedgerSave(bool landed) : IMetaTaggerStateFilePromoter
    {
        private int _saves;

        public void Promote(string tempPath, string destinationPath)
        {
            var interrupts = destinationPath.EndsWith("meta-tagger-state.json", StringComparison.Ordinal) && ++_saves == 2;
            if (!interrupts || landed) { File.Move(tempPath, destinationPath, overwrite: true); }
            if (interrupts) { throw new IOException("Injected ledger failure."); }
        }
    }

    // The first daily run passes the waiting item and the second completes the cycle with a protected item.
    private static (PluginConfiguration Configuration, InMemoryMetaTaggerHost Host, Movie Waiting) SplitCycleWithAWaitingItem()
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.MaxItemsPerRun = 1;
        configuration.StaleTagMode = StaleTagMode.Remove;
        var waiting = new Movie { Id = new Guid(1, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var last = new Movie { Id = new Guid(2, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        return (configuration, new InMemoryMetaTaggerHost(configuration, [waiting, last]), waiting);
    }

    // 0.2.0 skipped the item for backfill. Item Apply then recorded meta:genre:drama, and meta:genre:old is still unrecorded.
    private async Task<(PluginConfiguration Configuration, InMemoryMetaTaggerHost Host, Movie Item)> UpgradedCycleThatPassedARecordedItemAsync(bool previewOnly = false)
    {
        var cycle = SplitCycleWithAWaitingItem();
        cycle.Configuration.PreviewOnly = previewOnly;
        await RunDailyTaskAsync(cycle.Host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(cycle.Host).ApplyItemAsync(cycle.Waiting.Id, CancellationToken.None);
        return cycle;
    }

    private async Task KeepOnlyVersion020CursorFieldsAsync()
    {
        var path = Path.Combine(_directory, "meta-tagger-state.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var cursors = ledger["runCursors"]!.AsObject();
        var (profile, cursor) = Assert.Single(cursors);
        cursors[profile] = new JsonObject
        {
            ["pendingItemIds"] = cursor!["pendingItemIds"]!.DeepClone(), ["nextIndex"] = cursor["nextIndex"]!.DeepClone()
        };
        await File.WriteAllTextAsync(path, ledger.ToJsonString());
    }

    private MetaTaggerDashboardController Dashboard() => new(new MetaTaggerStateStore(_directory), () => null);

    private async Task<string[]> LatestGuidanceAsync() => (await Dashboard().GetRunsAsync(CancellationToken.None))[0].Guidance;

    private sealed class RefusedHistoryIndex(int allowed) : IMetaTaggerStateFilePromoter
    {
        private int _saves;

        public void Promote(string tempPath, string destinationPath)
        {
            if (destinationPath.EndsWith("run-history.json", StringComparison.Ordinal) && ++_saves > allowed)
            {
                throw new IOException("Injected history failure.");
            }
            File.Move(tempPath, destinationPath, overwrite: true);
        }
    }

    private static PluginConfiguration UnauthorizedLibraryWithNextRunClaim() => new()
    {
        PreviewOnly = false, ClaimExistingGeneratedTagsOnNextRun = true,
        Installation = new InstallationState
        {
            InstallationId = Guid.NewGuid(), Origin = InstallationOrigin.Established, MigrationVersion = 1
        }
    };

    // A ledger without saved settings is an earlier installation the owner must confirm.
    private async Task<Plugin> CreateConfirmedPluginWithNextRunClaimAsync(PluginConfiguration settings)
    {
        var dataPath = Path.Combine(_directory, "plugins", "Jellyfin.Plugin.MetaTagger");
        await new MetaTaggerStateStore(dataPath).SaveAsync(new MetaTaggerState(), CancellationToken.None);
        var plugin = CreatePersistedPlugin();
        CreateRunner(new PersistedConfigurationHost(plugin, [])).ConfirmInstallation();
        settings.ClaimExistingGeneratedTagsOnNextRun = true;
        plugin.UpdateConfiguration(settings);
        return plugin;
    }

    private Task RunDailyTaskAsync(IMetaTaggerHost host)
        => new ScheduledTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);

    private async Task<string[]> RecordedTagsAsync(BaseItem item)
    {
        var state = await new MetaTaggerStateStore(_directory).LoadAsync(CancellationToken.None);
        return state.Items.TryGetValue(item.Id.ToString("N"), out var entry) ? entry.LastAppliedTags.Order().ToArray() : [];
    }
}
