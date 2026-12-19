using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Fact]
    public async Task ScheduledApply_ReportsLiveCountsWithoutWaitingOrReadingFilesAndStopsById()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var config = new PluginConfiguration();
        var store = new MetaTaggerStateStore(_directory);
        var clock = new CancellableItemClock();
        var runner = CreateRunner(new InMemoryMetaTaggerHost(config, [item]), store, clock);
        using var cancellation = new CancellationTokenSource();
        var task = new ApplyMetadataTagTask(runner).ExecuteAsync(new NoOpProgress(), cancellation.Token);
        await clock.DelayEntered.Task.WaitAsync(AsyncTestTimeout);
        try
        {
            var files = Directory.GetFiles(_directory, "*", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            foreach (var file in files) { File.SetLastAccessTimeUtc(file, DateTime.UnixEpoch); }
            var current = Assert.IsType<MetaTaggerRunStatus>(runner.GetCurrentRun());
            Assert.Equal("Running", current.State);
            var controller = new MetaTaggerDashboardController(store, () => config, runner);
            var conflict = Assert.IsType<ConflictObjectResult>(controller.StartItemApply(item.Id).Result);
            Assert.Equal(current.RunId, Assert.IsType<MetaTaggerRunStatus>(conflict.Value).RunId);
            var status = await Task.Run(() => controller.GetRunStatus(current.RunId)).WaitAsync(AsyncTestTimeout);
            Assert.Equal(1, status.Value!.ItemsScanned);
            Assert.Equal(1, status.Value.WritesApplied);
            Assert.All(files, file => Assert.Equal(DateTime.UnixEpoch, File.GetLastAccessTimeUtc(file)));
            Assert.True(runner.CancelRun(current.RunId));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(AsyncTestTimeout));
            Assert.Equal("Cancelled", runner.GetRunStatus(current.RunId)?.State);
            Assert.Equal("Cancelled", (await store.LoadRunAsync(current.RunId, CancellationToken.None))?.Outcome);
        }
        finally { await cancellation.CancelAsync(); }
    }

    [Fact]
    public async Task DashboardLibraryApply_GrantsBackfillAndPreviewDoesNot()
    {
        var plugin = CreateFreshGenerationPlugin();
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var runner = CreateRunner(new PersistedConfigurationHost(plugin, [item]));
        var controller = new MetaTaggerDashboardController(new MetaTaggerStateStore(_directory), () => plugin.Configuration, runner);
        var preview = Assert.IsType<AcceptedResult>(controller.StartPreview().Result);
        var check = await WaitForRun(runner, Assert.IsType<MetaTaggerRunStatus>(preview.Value).RunId);
        Assert.Equal("None", check.Summary!.BackfillAuthorization);
        Assert.Equal(0, check.WritesApplied);
        var apply = Assert.IsType<AcceptedResult>(controller.StartApply().Result);
        var result = await WaitForRun(runner, Assert.IsType<MetaTaggerRunStatus>(apply.Value).RunId);
        Assert.Equal("Item types", result.Summary!.BackfillAuthorization);
        Assert.Equal(1, result.WritesApplied);
        Assert.Equal(["meta:genre:drama"], item.Tags);
    }

    [Fact]
    public async Task FinishedRunHandles_DescribeTheirScopeOutcomeAndNextStep()
    {
        Movie[] items = [new() { Id = Guid.NewGuid(), Genres = ["Drama"] }, new() { Id = Guid.NewGuid(), Genres = ["Comedy"] }];
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration { MaxItemsPerRun = 1 }, items));

        var library = await WaitForRun(runner, runner.StartRun(RunRequest.DashboardApply).RunId);
        var item = await WaitForRun(runner, runner.StartItemApply(items[1].Id).RunId);

        Assert.Equal("Selected item types across all libraries", library.ScopeLabel);
        Assert.Equal(["RunLimitContinue"], library.Guidance!);
        Assert.Equal("Run limit reached", library.Summary!.OutcomeLabel);
        Assert.Equal("warning", library.Summary.Tone);
        Assert.Equal("One item", item.ScopeLabel);
        Assert.Equal([], item.Guidance!);
        Assert.Equal("Completed", item.Summary!.OutcomeLabel);
    }

    [Fact]
    public async Task PostScan_RegistersTheSameRunIdAsHistory()
    {
        var config = new PluginConfiguration { RunAfterLibraryScan = true, MinimumMinutesBetweenAutoRuns = 0 };
        var store = new MetaTaggerStateStore(_directory);
        var clock = new ItemApprovalClock();
        var runner = CreateRunner(new InMemoryMetaTaggerHost(config, [new Movie { Id = Guid.NewGuid() }]), store, clock);
        await new LibraryPostScanTask(runner, store, clock).Run(new NoOpProgress(), CancellationToken.None);
        var record = Assert.Single(await store.LoadRunsAsync(CancellationToken.None));
        Assert.Equal(record.RunId, runner.GetCurrentRun()?.RunId);
    }
}
