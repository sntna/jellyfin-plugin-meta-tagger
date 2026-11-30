using Jellyfin.Plugin.MetaTagger;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Fact]
    public async Task Generation_ExplicitLibraryApplyWithUnreadableLedger_FallsBackWithoutAuthorizingBackfill()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        await CreateRunner(new PersistedConfigurationHost(plugin, [movie]))
            .RunAsync(new NoOpProgress(), CancellationToken.None);
        var ledgerPath = Path.Combine(_directory, "meta-tagger-state.json");
        var ledger = await File.ReadAllTextAsync(ledgerPath);
        await File.WriteAllTextAsync(ledgerPath, "{ interrupted");
        await File.WriteAllTextAsync(ledgerPath + ".bak", "{ also interrupted");
        var runner = CreateRunner(new PersistedConfigurationHost(CreatePersistedPlugin(), [movie]));

        var summary = await runner.RunAsync(new NoOpProgress(), CancellationToken.None,
            new MetaTaggerRunOptions { PreviewOnly = false });

        Assert.Equal("Preview fallback", summary.Outcome);
        Assert.True(summary.PreviewOnly);
        Assert.Equal(0, summary.WritesApplied);
        Assert.Empty(movie.Tags);
        var reopened = CreateRunner(new PersistedConfigurationHost(CreatePersistedPlugin(), [movie]));
        var status = await reopened.GetGenerationStatusAsync(CancellationToken.None);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Equal("None", summary.BackfillAuthorization);

        await File.WriteAllTextAsync(ledgerPath, ledger);
        File.Delete(ledgerPath + ".bak");
        var automatic = await reopened.RunAsync(new NoOpProgress(), CancellationToken.None);
        Assert.Equal(1, automatic.ItemsSkippedBaseline);
        Assert.Empty(movie.Tags);
    }

    [Fact]
    public async Task Generation_ExplicitLibraryApplyWithFailedLedgerPreparation_FallsBackWithoutAuthorizingBackfill()
    {
        var plugin = CreateFreshGenerationPlugin();
        var movie = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        await CreateRunner(new PersistedConfigurationHost(plugin, [movie]))
            .RunAsync(new NoOpProgress(), CancellationToken.None);
        plugin.Configuration.StaleTagMode = StaleTagMode.Remove;
        plugin.SaveConfiguration();
        var backupPath = Path.Combine(_directory, "meta-tagger-state.json.bak");
        File.Delete(backupPath);
        Directory.CreateDirectory(backupPath);
        // Recover storage when Jellyfin supplies the items. The run has already chosen its mode.
        var host = new PersistedConfigurationHost(CreatePersistedPlugin(), [movie])
        {
            BeforeQuery = () => Directory.Delete(backupPath),
        };
        var runner = CreateRunner(host);

        var summary = await runner.RunTaskAsync(new NoOpProgress(), CancellationToken.None,
            new MetaTaggerRunOptions { PreviewOnly = false }, authorizeBackfill: true);

        Assert.Equal("Preview fallback", summary.Outcome);
        Assert.True(summary.PreviewOnly);
        Assert.Equal(0, summary.WritesApplied);
        Assert.Empty(movie.Tags);
        var reopened = CreateRunner(new PersistedConfigurationHost(CreatePersistedPlugin(), [movie]));
        var status = await reopened.GetGenerationStatusAsync(CancellationToken.None);
        Assert.Empty(status.AuthorizedItemTypes);
        Assert.Equal("None", summary.BackfillAuthorization);
    }
}
