using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Theory]
    [InlineData("changes", "Changes", true, "neutral")]
    [InlineData("lookup-failed", "Failed", true, "error")]
    [InlineData("deleted", "Unavailable", false, "error")]
    [InlineData("locked", "Protected", false, "neutral")]
    [InlineData("skip-tag", "Protected", false, "neutral")]
    [InlineData("disabled", "Disabled", false, "neutral")]
    [InlineData("type-not-selected", "OutOfScope", false, "neutral")]
    [InlineData("uncertain-installation", "InstallationUnavailable", false, "neutral")]
    public async Task ItemPreview_DecidesWhetherApplyIsAvailable(string scenario, string status, bool canApply, string tone)
    {
        var item = new Movie
        {
            Id = Guid.NewGuid(), Genres = ["Drama"], IsLocked = scenario == "locked",
            Tags = scenario == "skip-tag" ? ["manual:tagger:skip"] : []
        };
        var configuration = new PluginConfiguration
        {
            IsEnabled = scenario != "disabled", IncludeMovies = scenario != "type-not-selected",
            EnableAudioLanguages = scenario == "lookup-failed",
            Installation = scenario == "uncertain-installation"
                ? new InstallationState { InstallationId = Guid.NewGuid(), Origin = InstallationOrigin.Uncertain } : null
        };
        var host = new InMemoryMetaTaggerHost(configuration, scenario == "deleted" ? [] : [item]);
        host.StreamLookup = _ => throw new IOException("Tracks are unavailable.");
        var runner = CreateRunner(host, new MetaTaggerStateStore(_directory));

        var inspection = await runner.PreviewItemAsync(item.Id, CancellationToken.None);

        Assert.Equal(status, inspection.Status);
        Assert.Equal(canApply, inspection.CanApply);
        Assert.Equal(tone, inspection.Tone);
    }

    [Fact]
    public async Task ItemExample_InvalidDraftSettingsBlockApply()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), new MetaTaggerStateStore(_directory));

        var inspection = await runner.InspectItemAsync(item.Id,
            new PluginConfiguration { GeneratedTagPrefix = "manual", ManualTagPrefix = "manual" }, CancellationToken.None);

        Assert.Equal("InvalidSettings", inspection.Status);
        Assert.False(inspection.CanApply);
        Assert.Equal("error", inspection.Tone);
    }
}
