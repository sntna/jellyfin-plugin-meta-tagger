using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

[CollectionDefinition(nameof(MetaTaggerRunnerTests.RunFormatTests), DisableParallelization = true)]
public sealed class RunFormatCollection;

public sealed partial class MetaTaggerRunnerTests
{
    [Collection(nameof(RunFormatTests))]
    public sealed class RunFormatTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        [Fact]
        public async Task PreviewUsesTheOnceValidatedNamespaceForEveryItem()
        {
            using var fixture = new MetaTaggerRunnerTests();
            // Validation falls back to "meta". Validating that prefix again strips its trailing "a".
            var settings = new PluginConfiguration { GeneratedTagPrefix = "", TagSeparator = "a" };
            var movies = new[] { new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] },
                new Movie { Id = Guid.NewGuid(), Genres = ["Comedy"] } };
            var store = new MetaTaggerStateStore(fixture._directory);
            var runner = fixture.CreateRunner(new InMemoryMetaTaggerHost(settings, movies), store);

            await new PreviewMetadataTagTask(runner).ExecuteAsync(new NoOpProgress(), CancellationToken.None);

            var state = await store.LoadAsync(CancellationToken.None);
            Assert.Equal(["metaagenreadrama"], state.Items[movies[0].Id.ToString("N")].LastGeneratedTags);
            Assert.Equal(["metaagenreacomedy"], state.Items[movies[1].Id.ToString("N")].LastGeneratedTags);
        }

        [Fact]
        public async Task ThousandItemPreviewAllocatesLessThanRepeatedValidation()
        {
            using var fixture = new MetaTaggerRunnerTests();
            var settings = new PluginConfiguration { EnableExistingTagsAsKeywords = true };
            var movies = Enumerable.Range(0, 1000).Select(_ => new Movie
            {
                Id = Guid.NewGuid(), Genres = ["Drama", "Comedy", "Adventure"],
                Tags = ["favorite", "classic", "manual:keep", "meta:genre:music"]
            }).ToArray();
            var store = new MetaTaggerStateStore(fixture._directory);
            var runner = fixture.CreateRunner(new InMemoryMetaTaggerHost(settings, movies), store);
            var task = new PreviewMetadataTagTask(runner);
            var progress = new NoOpProgress();

            var before = GC.GetTotalAllocatedBytes(precise: true);
            await task.ExecuteAsync(progress, CancellationToken.None);
            var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;

            output.WriteLine($"Preview allocated {bytes:N0} bytes.");
            var state = await store.LoadAsync(CancellationToken.None);
            Assert.Equal(1000, state.Items.Count);
            Assert.Equal(5, state.Items[movies[0].Id.ToString("N")].LastGeneratedTags.Length);
            // Midpoint between 60,502,584 bytes on fb0dc0b and 37,129,632 with the shared format.
            Assert.True(bytes < 48_816_108, $"Preview allocated {bytes:N0} bytes.");
        }
    }
}
