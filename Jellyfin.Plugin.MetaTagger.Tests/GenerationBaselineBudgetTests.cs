using Jellyfin.Plugin.MetaTagger;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generation_BaselineQueryTimeLimit_ReportsSelectedItemsRemaining(bool previewOnly)
    {
        var plugin = CreateFreshGenerationPlugin();
        plugin.Configuration.MaxRunMinutes = 1;
        plugin.SaveConfiguration();
        var first = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var second = new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] };
        var excluded = new Episode { Id = Guid.NewGuid(), Genres = ["Family"] };
        var clock = new ItemApprovalClock();
        var queries = 0;
        var host = new PersistedConfigurationHost(plugin, [first, second, first, excluded])
        {
            BeforeQuery = () =>
            {
                queries++;
                clock.UtcNow += TimeSpan.FromMinutes(2);
            }
        };
        var store = new MetaTaggerStateStore(_directory);
        var runner = CreateRunner(host, store, clock);

        var summary = await runner.RunLibraryAsync(previewOnly ? RunRequest.Preview : RunRequest.Apply, new NoOpProgress(), CancellationToken.None);

        Assert.True(summary.BudgetLimitReached);
        Assert.Equal(2, summary.ItemsRemaining);
        Assert.Equal(0, summary.ItemsProcessed);
        Assert.Equal(0, summary.WritesApplied);
        var record = Assert.Single(await store.LoadRunsAsync(CancellationToken.None));
        Assert.Equal("Budget limited", record.Outcome);
        Assert.Equal(2, record.Summary.ItemsRemaining);
        Assert.Equal(0, record.Summary.ItemsProcessed);
        Assert.Equal(1, queries);
        var reopened = CreateRunner(new PersistedConfigurationHost(CreatePersistedPlugin(), [first, second, excluded]));
        var beforeRetry = await reopened.GetGenerationStatusAsync(CancellationToken.None);
        Assert.Empty(beforeRetry.AuthorizedItemTypes);
        Assert.Empty(beforeRetry.AuthorizedItemIds);
        Assert.Equal("NotCaptured", beforeRetry.BaselineStatus);

        var automatic = await reopened.RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);

        Assert.Equal(2, automatic.ItemsSkippedBaseline);
        Assert.Equal(0, automatic.WritesApplied);
        var afterRetry = await reopened.GetGenerationStatusAsync(CancellationToken.None);
        Assert.Equal("Complete", afterRetry.BaselineStatus);
        Assert.Empty(afterRetry.AuthorizedItemTypes);
        Assert.Empty(afterRetry.AuthorizedItemIds);
        Assert.Empty(first.Tags);
        Assert.Empty(second.Tags);
        Assert.Empty(excluded.Tags);
    }

    [Fact]
    public async Task Generation_LibraryApply_LimitDuringBaselineVerificationGrantsNothing()
    {
        var plugin = CreateFreshGenerationPlugin();
        plugin.Configuration.MaxRunMinutes = 1;
        plugin.SaveConfiguration();
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"], Tags = ["Favorites"] };
        await CreateRunner(new PersistedConfigurationHost(plugin, [movie])).RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);
        var clock = new ItemApprovalClock();
        var disk = new MetaTaggerStateStore(_directory);
        var store = new ItemStateBoundary(disk, loadBaseline: async (count, checksum, token) =>
        {
            var itemIds = await disk.LoadBaselineAsync(count, checksum, token);
            clock.UtcNow += TimeSpan.FromMinutes(2);
            return itemIds;
        });
        var runner = CreateRunner(new PersistedConfigurationHost(CreatePersistedPlugin(), [movie]), store, clock);

        var summary = await runner.RunLibraryAsync(RunRequest.Apply, new NoOpProgress(), CancellationToken.None);

        Assert.Equal("None", summary.BackfillAuthorization);
        Assert.Equal("Budget limited", summary.Outcome);
        Assert.Equal("max-run-minutes", summary.BudgetLimitReason);
        Assert.Equal("Complete", summary.BaselineStatus);
        Assert.Equal(0, summary.WritesApplied);
        var record = await new MetaTaggerStateStore(_directory).LoadRunAsync(summary.RunId, CancellationToken.None);
        Assert.Equal("Budget limited", record!.Outcome);
        Assert.Equal("None", record.Summary.BackfillAuthorization);
        var reopened = CreateRunner(new PersistedConfigurationHost(CreatePersistedPlugin(), [movie]));
        var status = await reopened.GetGenerationStatusAsync(CancellationToken.None);
        Assert.Equal("Complete", status.BaselineStatus);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Empty(status.AuthorizedItemIds);

        var automatic = await reopened.RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);

        Assert.Equal(1, automatic.ItemsSkippedBaseline);
        Assert.Equal(0, automatic.WritesApplied);
        Assert.Equal(["Favorites"], movie.Tags);
    }
}
