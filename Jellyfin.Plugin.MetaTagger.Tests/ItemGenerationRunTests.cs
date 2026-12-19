using Jellyfin.Plugin.MetaTagger;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Fact]
    public async Task ItemRun_QueuedTimeDoesNotConsumeExecutionBudget()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var host = new InMemoryMetaTaggerHost(new PluginConfiguration { MaxRunMinutes = 1 }, [item]);
        var pause = new PauseIO();
        var store = new MetaTaggerStateStore(_directory) { BeforeIO = pause.WaitAsync };
        var clock = new ItemApprovalClock();
        var runner = CreateRunner(host, store, clock);
        var occupyingRun = runner.PreviewItemAsync(item.Id, CancellationToken.None);
        await pause.Entered.WaitAsync(AsyncTestTimeout);
        try
        {
            var queued = runner.StartItemApply(item.Id);
            Assert.Equal("Queued", queued.State);
            clock.UtcNow += TimeSpan.FromMinutes(2);
            pause.Release();
            var completed = await WaitForRun(runner, queued.RunId);
            Assert.Equal(1, completed.Summary!.WritesApplied);
            Assert.Equal("Completed", completed.State);
            Assert.Contains("meta:genre:drama", item.Tags);
        }
        finally { pause.Release(); await occupyingRun.WaitAsync(AsyncTestTimeout); }
    }

    [Fact]
    public async Task ItemRun_CancelsQueuedWorkWithoutWritingAndRejectsDuplicateStarts()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var host = new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]);
        var pause = new PauseIO();
        var store = new MetaTaggerStateStore(_directory) { BeforeIO = pause.WaitAsync };
        var runner = CreateRunner(host, store);
        var occupyingRun = runner.PreviewItemAsync(item.Id, CancellationToken.None);
        await pause.Entered.WaitAsync(AsyncTestTimeout);
        try
        {
            var queued = runner.StartItemApply(item.Id);
            Assert.Throws<RunBusyException>(() => runner.StartItemApply(item.Id));
            Assert.True(runner.CancelRun(queued.RunId));
            var cancelled = await WaitForRun(runner, queued.RunId);
            Assert.Equal("Cancelled", cancelled.State);
            Assert.Equal(0, cancelled.Summary!.WritesApplied);
            Assert.Empty(host.UpdateAttempts);
            Assert.False(runner.CancelRun(queued.RunId));
        }
        finally { pause.Release(); await occupyingRun.WaitAsync(AsyncTestTimeout); }
    }

    [Fact]
    public async Task ItemRun_ReportsCurrentWritesAndOldCancellationCannotStopANewRun()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]));
        var first = runner.StartItemApply(item.Id);
        var completed = await WaitForRun(runner, first.RunId);
        Assert.Equal("Completed", completed.State);
        Assert.Equal(1, completed.Summary!.WritesApplied);
        item.Genres = ["Comedy"];
        var second = runner.StartItemApply(item.Id);
        Assert.False(runner.CancelRun(first.RunId));
        Assert.Equal("Completed", (await WaitForRun(runner, second.RunId)).State);
        Assert.Contains("meta:genre:comedy", item.Tags);
    }

    [Fact]
    public async Task ItemRun_ControllerCanCancelRunningWorkAndReportsConfirmedWrites()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var config = new PluginConfiguration();
        var host = new InMemoryMetaTaggerHost(config, [item]);
        var store = new MetaTaggerStateStore(_directory);
        var clock = new CancellableItemClock();
        var runner = CreateRunner(host, store, clock);
        var controller = new MetaTaggerDashboardController(store, () => config, runner);
        var accepted = Assert.IsType<Microsoft.AspNetCore.Mvc.AcceptedResult>(controller.StartItemApply(item.Id).Result);
        var run = Assert.IsType<MetaTaggerRunStatus>(accepted.Value);
        await clock.DelayEntered.Task.WaitAsync(AsyncTestTimeout);
        Assert.Equal("Running", controller.GetRunStatus(run.RunId).Value!.State);
        Assert.IsType<Microsoft.AspNetCore.Mvc.AcceptedResult>(controller.CancelRun(run.RunId));
        var stopped = await WaitForRun(runner, run.RunId);
        Assert.Equal("Cancelled", stopped.State);
        Assert.Equal(1, stopped.Summary!.WritesApplied);
        Assert.Equal(["meta:genre:drama"], (await store.LoadAsync(CancellationToken.None)).Items[item.Id.ToString("N")].LastAppliedTags);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(controller.CancelRun(run.RunId));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(controller.GetRunStatus(Guid.NewGuid()).Result);
    }

    [Fact]
    public async Task ItemRun_RecoveryAndCancellationUseNewestRunBeyondRetentionLimit()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]));
        Guid firstId = default;
        for (var index = 0; index < 22; index++)
        {
            var run = runner.StartItemApply(item.Id);
            if (index == 0) { firstId = run.RunId; }
            try { Assert.Equal(run.RunId, runner.GetCurrentRun()!.RunId); }
            finally { await WaitForRun(runner, run.RunId); }
        }
        Assert.Null(runner.GetRunStatus(firstId));
    }

    private sealed class CancellableItemClock : IMetaTaggerClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
        internal TaskCompletionSource<bool> DelayEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            DelayEntered.TrySetResult(true);
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private static async Task<MetaTaggerRunStatus> WaitForRun(MetaTaggerRunner runner, Guid id)
    {
        using var timeout = new CancellationTokenSource(AsyncTestTimeout);
        while (true)
        {
            var run = runner.GetRunStatus(id)!;
            if (run.Summary is not null) { return run; }
            await Task.Delay(10, timeout.Token);
        }
    }
}
