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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NextRunClaim_StaysOnWhenItemApplyFollowsAVersion020CycleThatSkippedTheItem(bool previewOnly, bool startedUnderEvery)
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        configuration.PreviewOnly = previewOnly;
        configuration.ClaimExistingGeneratedTagsForCleanup = startedUnderEvery;
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        // Item Apply and Check changes first never record earlier tags, so they say nothing about the ones that wait.
        await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None);
        configuration.ClaimExistingGeneratedTagsForCleanup = false;
        if (startedUnderEvery) { await RecordTheSavedClaimRuleAsVersion020DidAsync(); }
        await CreateRunner(host).RunLibraryAsync(RunRequest.Preview, new NoOpProgress(), CancellationToken.None);

        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:drama"], await RecordedTagsAsync(waiting));
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());

        configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);

        Assert.Equal(previewOnly, (await RecordedTagsAsync(waiting)).Contains("meta:genre:old"));
        Assert.Equal(previewOnly, waiting.Tags.Contains("meta:genre:old"));
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Fact]
    public async Task NextRunClaim_ClearsWhenOnlyALaterTagIsUnrecordedAfterAVersion020CycleSkippedTheItem()
    {
        var (configuration, host, waiting) = SplitCycleWithAWaitingItem();
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None);
        waiting.Tags = ["meta:genre:drama", "meta:genre:hand-entered"];

        await RunDailyTaskAsync(host);
        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:drama", "meta:genre:hand-entered"], waiting.Tags);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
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
        await LoseLatestRunDetailsAsync("missing");

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenAVersion020CycleCouldNotReadTheItem()
    {
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        host.BeforeLookup = _ => throw new IOException("Injected lookup failure.");
        await RunDailyTaskAsync(host);
        host.BeforeLookup = null;
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(item.Id, CancellationToken.None);

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("truncated")]
    [InlineData("interrupted")]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenHistoryCannotShowWhatAVersion020CycleDid(string history)
    {
        // An older cycle skipped the item. The latest one recorded and removed its tag, but history cannot show that.
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        var last = new Movie { Id = new Guid(3, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        host = new InMemoryMetaTaggerHost(configuration, [.. host.CurrentItems, last]);
        configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);
        await CreateRunner(host).ApplyItemAsync(item.Id, CancellationToken.None);
        configuration.MaxItemsPerRun = 1;
        await RunDailyTaskAsync(host);
        Assert.Equal(["meta:genre:drama"], item.Tags);
        await KeepOnlyVersion020CursorFieldsAsync();
        await LoseLatestRunDetailsAsync(history);
        item.Tags = ["meta:genre:drama", "meta:genre:old"];

        await RunDailyTaskAsync(host);
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        // An unreadable history index cannot list the run, but the saved summary still can.
        var summary = (await new MetaTaggerStateStore(_directory).LoadSummaryAsync(CancellationToken.None))!;
        Assert.Equal(0, summary.ItemsRemaining);
        Assert.Contains("EarlierTagsUnverified", MetaTaggerRunRules.Guidance(
            "Apply", summary.Invocation, MetaTaggerRunSummaryFormatter.LibraryScope, summary.Outcome, summary));
        await RunDailyTaskAsync(host);
        Assert.Equal(["meta:genre:drama", "meta:genre:old"], item.Tags);
    }

    [Theory]
    [InlineData("item locked", false)]
    [InlineData("skip tag added", false)]
    [InlineData("tag removed", false)]
    [InlineData("another item waits", true)]
    public async Task NextRunClaim_DoesNotSayToRunApplyFirstWhenNoUnprovenTagIsLeftBehind(string change, bool staysOn)
    {
        var (configuration, host, item) = SplitCycleWithAWaitingItem();
        var last = new Movie { Id = new Guid(3, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        host = new InMemoryMetaTaggerHost(configuration, [.. host.CurrentItems, last]);
        await RunDailyTaskAsync(host);
        await KeepOnlyVersion020CursorFieldsAsync();
        await CreateRunner(host).ApplyItemAsync(item.Id, CancellationToken.None);
        await LoseLatestRunDetailsAsync("missing");
        await RunDailyTaskAsync(host);
        item.IsLocked = change == "item locked";
        if (change == "skip tag added") { item.Tags = [.. item.Tags, "manual:tagger:skip"]; }
        if (change == "tag removed") { item.Tags = ["meta:genre:drama"]; }
        if (change == "another item waits") { last.Tags = ["meta:genre:older"]; }

        await RunDailyTaskAsync(host);

        Assert.Equal(staysOn, configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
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

        await RunDailyTaskAsync(host);
        waiting.Tags = ["meta:genre:drama", "meta:genre:hand-entered"];
        configuration.MaxItemsPerRun = 0;
        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["meta:genre:drama", "meta:genre:hand-entered"], waiting.Tags);
    }

    [Theory]
    [InlineData("tag removed")]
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
            "skip tag added" => ["meta:genre:old", "manual:tagger:skip"],
            _ => waiting.Tags
        };
        waiting.IsLocked = change == "item locked";
        host.CurrentItems = host.CurrentItems.Where(item => item != waiting || change != "item deleted").ToArray();

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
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
        Assert.Equal(waiting.Id.ToString("N"), Assert.Single(run!.Items, item => item.Outcome == "Failed").ItemId);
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

    // Version 0.2.0 recorded the saved setting for item Apply, which never used it.
    private async Task RecordTheSavedClaimRuleAsVersion020DidAsync()
    {
        var store = new MetaTaggerStateStore(_directory);
        var run = (await store.LoadRunAsync((await store.LoadRunsAsync(CancellationToken.None))[0].RunId, CancellationToken.None))!;
        run.RecordedRules!["Claim existing generated tags"] = "On";
        await store.SaveRunAsync(run, CancellationToken.None);
    }

    private async Task LoseLatestRunDetailsAsync(string history)
    {
        var index = Path.Combine(_directory, "run-history.json");
        if (history == "missing") { File.Delete(index); return; }
        if (history == "unreadable") { await File.WriteAllTextAsync(index, "{"); return; }
        var store = new MetaTaggerStateStore(_directory);
        var run = (await store.LoadRunAsync((await store.LoadRunsAsync(CancellationToken.None))[0].RunId, CancellationToken.None))!;
        run.Items = [];
        run.DetailsTruncated = history == "truncated";
        if (history == "interrupted") { run.Outcome = "Running"; }
        await store.SaveRunAsync(run, CancellationToken.None);
    }

    private async Task<string[]> LatestGuidanceAsync()
        => MetaTaggerRunRules.View((await new MetaTaggerStateStore(_directory).LoadRunsAsync(CancellationToken.None))[0]).Guidance;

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
