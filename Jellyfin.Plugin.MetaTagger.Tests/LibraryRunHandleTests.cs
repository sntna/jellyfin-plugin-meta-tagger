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
            var current = Assert.IsType<MetaTaggerRunStatus>(runner.GetCurrentRun());
            Assert.Equal("Running", current.State);
            var controller = new MetaTaggerDashboardController(store, () => config, runner);
            var conflict = Assert.IsType<ConflictObjectResult>(controller.StartItemApply(item.Id).Result);
            Assert.Equal(current.RunId, Assert.IsType<MetaTaggerRunStatus>(conflict.Value).RunId);
            var files = Directory.GetFiles(_directory, "*", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            var locks = new List<FileStream>();
            try
            {
                // Reading a locked file throws IOException, whether or not the mount records access times.
                foreach (var file in files) { locks.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)); }
                var status = await Task.Run(() => controller.GetRunStatus(current.RunId)).WaitAsync(AsyncTestTimeout);
                Assert.Equal("Running", status.Value!.State);
                Assert.Equal(1, status.Value.ItemsScanned);
                Assert.Equal(1, status.Value.WritesApplied);
                Assert.Equal(current.RunId, runner.GetCurrentRun()?.RunId);
            }
            finally { locks.ForEach(handle => handle.Dispose()); }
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

    [Fact]
    public async Task PostScan_StoppedFromDashboard_ReturnsToJellyfinAndRecordsCancelled()
    {
        var config = new PluginConfiguration { RunAfterLibraryScan = true, MinimumMinutesBetweenAutoRuns = 0 };
        var pause = new PauseIO();
        var store = new MetaTaggerStateStore(_directory) { BeforeIO = pause.WaitAsync };
        var clock = new ItemApprovalClock();
        var runner = CreateRunner(new InMemoryMetaTaggerHost(config, [new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] }]), store, clock);
        var controller = new MetaTaggerDashboardController(store, () => config, runner);
        // Jellyfin's scan token is never cancelled. Only the dashboard stops the run.
        var scan = new LibraryPostScanTask(runner, store, clock).Run(new NoOpProgress(), CancellationToken.None);
        await pause.Entered.WaitAsync(AsyncTestTimeout);
        var running = runner.GetCurrentRun()!;
        Assert.Equal("Running", running.State);

        Assert.IsType<AcceptedResult>(controller.CancelRun(running.RunId));
        pause.Release();

        // Jellyfin 12 rethrows OperationCanceledException from a post-scan task and abandons the scan.
        Assert.Null(await Record.ExceptionAsync(() => scan.WaitAsync(AsyncTestTimeout)));
        Assert.Equal("Cancelled", controller.GetRunStatus(running.RunId).Value!.State);
        Assert.Equal("Cancelled", (await controller.GetRunAsync(running.RunId, null, CancellationToken.None)).Value!.Outcome);
    }

    [Fact]
    public async Task PostScan_StoppedFromDashboardWhileQueued_ReturnsToJellyfin()
    {
        var config = new PluginConfiguration { RunAfterLibraryScan = true, MinimumMinutesBetweenAutoRuns = 0 };
        var pause = new PauseIO();
        var store = new MetaTaggerStateStore(_directory) { BeforeIO = pause.WaitAsync };
        var clock = new ItemApprovalClock();
        var runner = CreateRunner(new InMemoryMetaTaggerHost(config, [new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] }]), store, clock);
        var controller = new MetaTaggerDashboardController(store, () => config, runner);
        var removalPreview = runner.PreviewCleanupAsync(null, new NoOpProgress(), CancellationToken.None);
        await pause.Entered.WaitAsync(AsyncTestTimeout);
        try
        {
            var scan = new LibraryPostScanTask(runner, store, clock).Run(new NoOpProgress(), CancellationToken.None);
            var queued = runner.GetCurrentRun()!;
            Assert.Equal("Queued", queued.State);

            Assert.IsType<AcceptedResult>(controller.CancelRun(queued.RunId));

            Assert.Null(await Record.ExceptionAsync(() => scan.WaitAsync(AsyncTestTimeout)));
            Assert.Equal("Cancelled", controller.GetRunStatus(queued.RunId).Value!.State);
        }
        finally { pause.Release(); }
        await removalPreview.WaitAsync(AsyncTestTimeout);
    }

    [Fact]
    public async Task PostScan_CancelledByJellyfin_StillThrowsSoJellyfinStopsTheScan()
    {
        var config = new PluginConfiguration { RunAfterLibraryScan = true, MinimumMinutesBetweenAutoRuns = 0 };
        var pause = new PauseIO();
        var store = new MetaTaggerStateStore(_directory) { BeforeIO = pause.WaitAsync };
        var clock = new ItemApprovalClock();
        var runner = CreateRunner(new InMemoryMetaTaggerHost(config, [new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] }]), store, clock);
        using var libraryScan = new CancellationTokenSource();
        var scan = new LibraryPostScanTask(runner, store, clock).Run(new NoOpProgress(), libraryScan.Token);
        await pause.Entered.WaitAsync(AsyncTestTimeout);

        await libraryScan.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(AsyncTestTimeout));
    }
}
