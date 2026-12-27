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
    public async Task NextRunClaim_SaysToRunApplyFirstAndRecordsTheWaitingTagAfterThat(bool previewOnly)
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(new PluginConfiguration { PreviewOnly = previewOnly });
        var host = new PersistedConfigurationHost(plugin, [existing]);

        await RunDailyTaskAsync(host);

        Assert.False(CreatePersistedPlugin().Configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await RecordedTagsAsync(existing));
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());

        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        plugin.UpdateConfiguration(new PluginConfiguration { PreviewOnly = previewOnly, ClaimExistingGeneratedTagsOnNextRun = true });
        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:drama", "meta:genre:old"], await RecordedTagsAsync(existing));
        Assert.False(CreatePersistedPlugin().Configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_KeepsATagTypedAfterTheCycleWhenAnotherItemStillWaits(bool addedAfterTheCycle)
    {
        var waiting = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var other = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(
            new PluginConfiguration { PreviewOnly = false, StaleTagMode = StaleTagMode.Remove });
        List<BaseItem> items = addedAfterTheCycle ? [waiting] : [waiting, other];
        var host = new PersistedConfigurationHost(plugin, items);
        if (!addedAfterTheCycle) { await CreateRunner(host).ApplyItemAsync(other.Id, CancellationToken.None); }
        await RunDailyTaskAsync(host);
        if (addedAfterTheCycle)
        {
            items.Add(other);
            await RunDailyTaskAsync(host);
        }
        Assert.Equal(["meta:genre:comedy"], other.Tags);
        other.Tags = ["meta:genre:comedy", "meta:genre:hand-entered"];

        await RunDailyTaskAsync(host);

        Assert.Equal(["meta:genre:comedy", "meta:genre:hand-entered"], other.Tags);
        Assert.Equal(["meta:genre:comedy"], await RecordedTagsAsync(other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenTheLastRunOfASplitCycleClearsIt(bool applyItemBetweenRuns)
    {
        var (configuration, host, waiting) = LibraryWithAWaitingItem();
        configuration.MaxItemsPerRun = 1;
        await RunDailyTaskAsync(host);
        Assert.True(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.DoesNotContain("EarlierTagsUnverified", await LatestGuidanceAsync());
        // Item Apply records only current tags, so the old tag stays unrecorded.
        if (applyItemBetweenRuns) { await CreateRunner(host).ApplyItemAsync(waiting.Id, CancellationToken.None); }

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Contains("meta:genre:old", waiting.Tags);
        Assert.Equal(["EarlierTagsUnverified"], await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData(true, "META:Genre:Old")]
    [InlineData(false, "Favorite")]
    [InlineData(false, "meta:manual:keep")]
    [InlineData(false, "meta:genre:old", "meta:manual:tagger:skip")]
    [InlineData(false, "meta:genre:old", "meta:manual:tagger:lock")]
    public async Task NextRunClaim_SaysToRunApplyFirstOnlyForTagsItCouldRecord(bool says, params string[] tags)
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.ManualTagPrefix = "meta:manual";
        var host = new InMemoryMetaTaggerHost(configuration, [new Movie { Id = Guid.NewGuid(), Tags = tags }]);
        var lookups = 0;
        host.BeforeLookup = _ => lookups++;

        await RunDailyTaskAsync(host);

        // The check after the cycle reads only items that were listed with a tag it could record.
        Assert.Equal(tags.Contains("meta:genre:old", StringComparer.OrdinalIgnoreCase) ? 2 : 1, lookups);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(says ? ["EarlierTagsUnverified"] : [], await LatestGuidanceAsync());
    }

    // The run lists its items once. A person can change an item before the cycle ends.
    [Theory]
    [InlineData("lock removed", true)]
    [InlineData("skip tag removed", true)]
    [InlineData("lock added", false)]
    [InlineData("lock on Tags added", false)]
    [InlineData("skip tag added", false)]
    [InlineData("tag removed", false)]
    [InlineData("item deleted", false)]
    public async Task NextRunClaim_SaysToRunApplyFirstByTheItemAsItIsWhenTheCycleEnds(string change, bool says)
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        // The cycle uses up the item limit. The check after it does not count against that limit.
        configuration.MaxItemsPerRun = 1;
        var listed = new Movie { Id = Guid.NewGuid(), Tags = ["meta:genre:old"], IsLocked = change == "lock removed" };
        if (change == "skip tag removed") { listed.Tags = ["meta:genre:old", "manual:tagger:skip"]; }
        var current = new Movie
        {
            Id = listed.Id, IsLocked = change == "lock added", LockedFields = change == "lock on Tags added" ? [MetadataField.Tags] : [],
            Tags = change switch
            {
                "skip tag added" => ["meta:genre:old", "manual:tagger:skip"],
                "tag removed" => [],
                _ => ["meta:genre:old"]
            }
        };
        var host = new InMemoryMetaTaggerHost(configuration, [listed]) { CurrentItems = change == "item deleted" ? [] : [current] };

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(says, (await LatestGuidanceAsync()).Contains("EarlierTagsUnverified"));
    }

    // Lookups 1 to 3 visit the queue. Lookup 4 is the first check after the cycle.
    [Theory]
    [InlineData("read fails")]
    [InlineData("time limit")]
    [InlineData("cancelled")]
    public async Task NextRunClaim_StopsTheCheckAfterTheCycle(string stop)
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        configuration.MaxRunMinutes = 1;
        Movie[] waiting = [.. Enumerable.Range(1, 3).Select(_ => new Movie { Id = Guid.NewGuid(), Tags = ["meta:genre:old"] })];
        var host = new InMemoryMetaTaggerHost(configuration, waiting);
        var clock = new ItemApprovalClock();
        using var cancellation = new CancellationTokenSource();
        var lookups = 0;
        host.BeforeLookup = _ =>
        {
            if (++lookups != 4) { return; }
            // This item no longer needs the instruction, so the check continues to the next one.
            foreach (var item in waiting) { item.IsLocked = true; }
            if (stop == "read fails") { throw new IOException("Injected lookup failure."); }
            if (stop == "time limit") { clock.UtcNow += TimeSpan.FromMinutes(1); }
            if (stop == "cancelled") { cancellation.Cancel(); }
        };
        var run = CreateRunner(host, clock: clock).RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), cancellation.Token);

        if (stop == "cancelled") { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run); }
        else { Assert.Equal(("Completed", 3, 0), ((await run).Outcome, (await run).ItemsScanned, (await run).Failures)); }

        Assert.Equal(4, lookups);
        Assert.Equal(stop == "cancelled", configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(stop != "cancelled", (await LatestGuidanceAsync()).Contains("EarlierTagsUnverified"));
        await RunDailyTaskAsync(host);
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
    }

    [Theory]
    [InlineData(StaleTagMode.Keep, false)]
    [InlineData(StaleTagMode.Keep, true)]
    [InlineData(StaleTagMode.Preview, false)]
    [InlineData(StaleTagMode.Remove, false)]
    [InlineData(StaleTagMode.Remove, true)]
    public async Task NextRunClaim_DoesNotSayToRunApplyFirstWhenTheCycleRecordedEveryTag(StaleTagMode mode, bool previewOnly)
    {
        var (configuration, host, _) = LibraryWithAWaitingItem();
        configuration.ClaimExistingGeneratedTagsOnNextRun = false;
        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        configuration.ClaimExistingGeneratedTagsOnNextRun = true;
        configuration.StaleTagMode = mode;
        configuration.PreviewOnly = previewOnly;
        // The listed copies keep the tags from before the run.
        var listed = host.CurrentItems.Select(item => new Movie { Id = item.Id, Genres = item.Genres, Tags = item.Tags }).ToArray();
        host = new InMemoryMetaTaggerHost(configuration, listed) { CurrentItems = host.CurrentItems };

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenAnItemItCouldRecordFailed()
    {
        var (configuration, host, waiting) = LibraryWithAWaitingItem();
        configuration.ClaimExistingGeneratedTagsOnNextRun = false;
        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        configuration.ClaimExistingGeneratedTagsOnNextRun = true;
        var failed = false;
        host.BeforeLookup = id =>
        {
            if (id != waiting.Id || failed) { return; }
            failed = true;
            throw new IOException("Injected lookup failure.");
        };

        await RunDailyTaskAsync(host);

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Equal(["PartialFailure", "EarlierTagsUnverified"], await LatestGuidanceAsync());
    }

    [Fact]
    public async Task NextRunClaim_ClearsWithoutTheInstructionWhenARecordRebuildRecordsTheWaitingItem()
    {
        var existing = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var plugin = await CreateConfirmedPluginWithNextRunClaimAsync(
            new PluginConfiguration { PreviewOnly = false, RebuildTrackingLedgerOnNextRun = true });

        await RunDailyTaskAsync(new PersistedConfigurationHost(plugin, [existing]));

        Assert.Equal(["meta:genre:old"], await RecordedTagsAsync(existing));
        Assert.False(plugin.Configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunClaim_DoesNotSayToRunApplyFirstInARunThatDoesNotClearIt(bool postScan)
    {
        var (configuration, host, _) = LibraryWithAWaitingItem();
        configuration.ClaimExistingGeneratedTagsOnNextRun = postScan;

        await CreateRunner(host).RunLibraryAsync(postScan ? RunRequest.PostScan : RunRequest.Daily, new NoOpProgress(), CancellationToken.None);

        Assert.Equal(postScan, configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Empty(await LatestGuidanceAsync());
    }

    [Theory]
    [InlineData("intact", 2)]
    [InlineData("missing", 1)]
    [InlineData("unreadable", 1)]
    [InlineData("never saved", 2)]
    [InlineData("saved only at the start", 2)]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenRunHistoryCannotShowTheRun(string history, int listedRuns)
    {
        var (configuration, host, _) = LibraryWithAWaitingItem();
        configuration.ClaimExistingGeneratedTagsOnNextRun = false;
        await RunDailyTaskAsync(host);
        configuration.ClaimExistingGeneratedTagsOnNextRun = true;
        var index = Path.Combine(_directory, "run-history.json");
        if (history == "unreadable") { await File.WriteAllTextAsync(index, "{"); }
        var refused = new RefusedHistoryIndex(history switch { "never saved" => 0, "saved only at the start" => 1, _ => int.MaxValue });

        await new ScheduledTagTask(CreateRunner(host, new MetaTaggerStateStore(_directory, refused)))
            .ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        if (history == "missing") { File.Delete(index); }

        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        var runs = await Dashboard().GetRunsAsync(CancellationToken.None);
        Assert.Equal(listedRuns, runs.Count);
        // Without an index, the store imports the saved summary as a legacy run.
        Assert.Equal(history == "missing" ? "Legacy summary" : "Completed", runs[0].Outcome);
        Assert.Equal(["EarlierTagsUnverified"], runs[0].Guidance);
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstInReviewWhenRunHistoryIsUnreadable()
    {
        var (configuration, host, _) = LibraryWithAWaitingItem();
        configuration.PreviewOnly = true;
        await RunDailyTaskAsync(host);
        await File.WriteAllTextAsync(Path.Combine(_directory, "run-history.json"), "{");

        Assert.Equal(["EarlierTagsUnverified"], (await Dashboard().GetLatestPreviewAsync(CancellationToken.None)).Run!.Guidance);
    }

    [Fact]
    public async Task RunHistory_ListsRunsWhenTheSavedSummaryIsUnreadable()
    {
        var (_, host, _) = LibraryWithAWaitingItem();
        await RunDailyTaskAsync(host);
        await File.WriteAllTextAsync(Path.Combine(_directory, "last-run-summary.json"), "{");

        Assert.Single(await Dashboard().GetRunsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task NextRunClaim_SaysToRunApplyFirstWhenTheLibraryBaselineCannotBeVerified()
    {
        var (configuration, host, waiting) = LibraryWithAWaitingItem();
        await new ApplyMetadataTagTask(CreateRunner(host)).ExecuteAsync(new NoOpProgress(), CancellationToken.None);
        File.Delete(Path.Combine(_directory, "meta-tagger-baseline.json"));

        await RunDailyTaskAsync(host);

        Assert.DoesNotContain("meta:genre:old", await RecordedTagsAsync(waiting));
        Assert.False(configuration.ClaimExistingGeneratedTagsOnNextRun);
        Assert.Contains("EarlierTagsUnverified", await LatestGuidanceAsync());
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

    // The first item waits for Apply tags now. The second one has nothing to record.
    private static (PluginConfiguration Configuration, InMemoryMetaTaggerHost Host, Movie Waiting) LibraryWithAWaitingItem()
    {
        var configuration = UnauthorizedLibraryWithNextRunClaim();
        var waiting = new Movie { Id = new Guid(1, 0, 0, new byte[8]), Genres = ["Drama"], Tags = ["meta:genre:old"] };
        var last = new Movie { Id = new Guid(2, 0, 0, new byte[8]), Tags = ["manual:tagger:skip"] };
        return (configuration, new InMemoryMetaTaggerHost(configuration, [waiting, last]), waiting);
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
