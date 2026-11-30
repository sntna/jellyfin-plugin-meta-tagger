using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    // Captured from the v0.2.0 runner with Movie backfill authorized and only genres enabled.
    private const string V020MovieApplyProfile = "v1-2a451ae497be1a9131b9a27ac414fa4b334fee40bf3e0e137d46eafb9fca1652";

    [Fact]
    public async Task RunAsync_ConfirmedCheckpointAppendsAndRestartsAtNextPendingItem()
    {
        var first = new Movie { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Genres = ["Drama"], Tags = ["Favorites"] };
        var next = new Movie { Id = Guid.Parse("22222222-2222-2222-2222-222222222222"), Genres = ["Drama"], Tags = ["Favorites"] };
        var configuration = ConfigurationWithNoItemTypes();
        configuration.IncludeMovies = true;
        configuration.EnableExistingTagsAsKeywords = false;
        var host = new InMemoryMetaTaggerHost(configuration, [first, next]);
        var store = new MetaTaggerStateStore(_directory);
        var state = new MetaTaggerState
        {
            Items = { ["unrelated"] = new() { ItemId = "unrelated", LastAppliedTags = ["meta:genre:action"] } },
            RunCursors = { ["unrelated"] = new() { PendingItemIds = ["other", "later"], NextIndex = 1 } }
        };
        await store.SaveAsync(state, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var path = Path.Combine(_directory, "meta-tagger-state.json");
        byte[] beforeWrite = [];
        host.BeforeWrite = () => beforeWrite = File.ReadAllBytes(path);
        host.AfterWrite = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateRunner(host, store).RunAsync(new NoOpProgress(), cancellation.Token, new() { PreviewOnly = false }));

        var checkpointed = await File.ReadAllBytesAsync(path);
        Assert.True(checkpointed.Length > beforeWrite.Length && checkpointed.AsSpan().StartsWith(beforeWrite),
            "A confirmed checkpoint must append without replacing the snapshot.");
        var reopened = new MetaTaggerStateStore(_directory);
        var recovered = await reopened.LoadAsync(CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], recovered.Items[first.Id.ToString("N")].LastAppliedTags);
        Assert.Equal(["meta:genre:action"], recovered.Items["unrelated"].LastAppliedTags);
        Assert.Equal("later", recovered.RunCursors["unrelated"].PendingItemIds[recovered.RunCursors["unrelated"].NextIndex]);
        Assert.Equal([next.Id.ToString("N")], PendingIds(Assert.Single(recovered.RunCursors, entry => entry.Key != "unrelated").Value));

        host.BeforeWrite = null;
        host.AfterWrite = null;
        await CreateRunner(host, reopened).RunAsync(new NoOpProgress(), CancellationToken.None, new() { PreviewOnly = false });
        Assert.Equal([first.Id.ToString("N"), next.Id.ToString("N")], host.UpdateAttempts.Select(attempt => attempt.ItemId));
        Assert.Equal(["Favorites", "meta:genre:drama"], next.Tags);
    }

    [Fact]
    public async Task RunAsync_ResumesTheV020LibraryApplyProfile()
    {
        var first = WritableMovie("11111111-1111-1111-1111-111111111111", "Action");
        var second = WritableMovie("22222222-2222-2222-2222-222222222222", "Drama");
        var third = WritableMovie("33333333-3333-3333-3333-333333333333", "Drama");
        var configuration = V020MovieApplyConfiguration();
        configuration.MaxWritesPerRun = 1;
        var host = new InMemoryMetaTaggerHost(configuration, [first, second, third]);
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "meta-tagger-state.json"),
            $$"""
            {"schemaVersion":1,"pluginVersion":"0.2.0","items":{},
             "runCursors":{"{{V020MovieApplyProfile}}":
               {"pendingItemIds":["11111111111111111111111111111111","22222222222222222222222222222222",
                                  "33333333333333333333333333333333"],"nextIndex":1}
             }
            }
            """);

        var summary = await CreateRunner(host).RunAsync(new NoOpProgress(), CancellationToken.None,
            new() { PreviewOnly = false });

        Assert.Equal(second.Id.ToString("N"), Assert.Single(host.UpdateAttempts).ItemId);
        Assert.Equal(1, summary.ItemsRemaining);
        var reloaded = await new MetaTaggerStateStore(_directory).LoadAsync(CancellationToken.None);
        Assert.Equal([third.Id.ToString("N")], PendingIds(Assert.Single(reloaded.RunCursors).Value));
    }

    [Fact]
    public async Task RunAsync_TrimmedResumeQueueCheckpointsAndRestartsAtNextPendingItem()
    {
        var first = WritableMovie("11111111-1111-1111-1111-111111111111", "Drama");
        var second = WritableMovie("22222222-2222-2222-2222-222222222222", "Drama");
        var third = WritableMovie("33333333-3333-3333-3333-333333333333", "Drama");
        var firstId = first.Id.ToString("N");
        var secondId = second.Id.ToString("N");
        var thirdId = third.Id.ToString("N");
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveAsync(new MetaTaggerState
        {
            PluginVersion = "0.2.0",
            Items = { ["unrelated"] = new() { ItemId = "unrelated", LastAppliedTags = ["meta:genre:action"] } },
            RunCursors =
            {
                [V020MovieApplyProfile] = new() { PendingItemIds = ["00000000000000000000000000000001", firstId, secondId, thirdId] },
                ["unrelated"] = new() { PendingItemIds = ["other", "later"], NextIndex = 1 }
            }
        }, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var path = Path.Combine(_directory, "meta-tagger-state.json");
        byte[] beforeWrite = [];
        var host = new InMemoryMetaTaggerHost(V020MovieApplyConfiguration(), [first, second, third])
        {
            BeforeWrite = () => beforeWrite = File.ReadAllBytes(path),
            AfterWrite = cancellation.Cancel
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateRunner(host, store).RunAsync(new NoOpProgress(), cancellation.Token, new() { PreviewOnly = false }));

        Assert.Equal(firstId, Assert.Single(host.UpdateAttempts).ItemId);
        var checkpointed = await File.ReadAllBytesAsync(path);
        Assert.True(checkpointed.Length > beforeWrite.Length && checkpointed.AsSpan().StartsWith(beforeWrite),
            "A confirmed checkpoint must append without replacing the trimmed snapshot.");

        var reopened = new MetaTaggerStateStore(_directory);
        var recovered = await reopened.LoadAsync(CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], recovered.Items[firstId].LastAppliedTags);
        Assert.Equal(["meta:genre:action"], recovered.Items["unrelated"].LastAppliedTags);
        Assert.Equal(["later"], PendingIds(recovered.RunCursors["unrelated"]));
        Assert.Equal([secondId, thirdId], PendingIds(recovered.RunCursors[V020MovieApplyProfile]));

        host.BeforeWrite = null;
        host.AfterWrite = null;
        await CreateRunner(host, reopened).RunAsync(new NoOpProgress(), CancellationToken.None, new() { PreviewOnly = false });
        Assert.Equal([firstId, secondId, thirdId], host.UpdateAttempts.Select(attempt => attempt.ItemId));
    }

    [Fact]
    public async Task RunAsync_ResumedQueueReportsProgressForRemainingItems()
    {
        var processed = WritableMovie("11111111-1111-1111-1111-111111111111", "Action");
        var firstPending = WritableMovie("22222222-2222-2222-2222-222222222222", "Drama");
        var lastPending = WritableMovie("33333333-3333-3333-3333-333333333333", "Drama");
        var firstPendingId = firstPending.Id.ToString("N");
        var lastPendingId = lastPending.Id.ToString("N");
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveAsync(new MetaTaggerState
        {
            PluginVersion = "0.2.0",
            RunCursors =
            {
                [V020MovieApplyProfile] = new()
                {
                    PendingItemIds = [processed.Id.ToString("N"), firstPendingId, lastPendingId],
                    NextIndex = 1
                }
            }
        }, CancellationToken.None);
        var host = new InMemoryMetaTaggerHost(V020MovieApplyConfiguration(), [processed, firstPending, lastPending]);
        var progress = new RecordingRunProgress();

        await CreateRunner(host, store).RunAsync(progress, CancellationToken.None, new() { PreviewOnly = false });

        Assert.Equal([firstPendingId, lastPendingId], host.UpdateAttempts.Select(attempt => attempt.ItemId));
        Assert.Equal([50d, 100d], progress.Values);
    }

    [Fact]
    public async Task RunAsync_CheckpointIncludesEarlierOwnershipRecognitionAndTheExactCursorAdvance()
    {
        var recognized = new Movie { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Genres = ["Drama"], Tags = ["Favorites", "meta:genre:drama"] };
        var written = new Movie { Id = Guid.Parse("22222222-2222-2222-2222-222222222222"), Genres = ["Drama"], Tags = ["Favorites"] };
        var pending = new Movie { Id = Guid.Parse("33333333-3333-3333-3333-333333333333"), Genres = ["Drama"], Tags = ["Favorites"] };
        var configuration = ConfigurationWithNoItemTypes();
        configuration.IncludeMovies = true;
        configuration.EnableExistingTagsAsKeywords = false;
        using var cancellation = new CancellationTokenSource();
        var host = new InMemoryMetaTaggerHost(configuration, [recognized, written, pending])
        {
            AfterWrite = cancellation.Cancel
        };
        var store = new MetaTaggerStateStore(_directory);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateRunner(host, store).RunAsync(new NoOpProgress(), cancellation.Token, new() { PreviewOnly = false }));

        var reloaded = await new MetaTaggerStateStore(_directory).LoadAsync(CancellationToken.None);
        Assert.Equal(written.Id.ToString("N"), Assert.Single(host.UpdateAttempts).ItemId);
        Assert.Equal(["meta:genre:drama"], reloaded.Items[recognized.Id.ToString("N")].LastAppliedTags);
        Assert.Equal(["meta:genre:drama"], reloaded.Items[written.Id.ToString("N")].LastAppliedTags);
        Assert.Equal([pending.Id.ToString("N")], PendingIds(Assert.Single(reloaded.RunCursors).Value));
    }

    private static PluginConfiguration V020MovieApplyConfiguration()
    {
        var configuration = TestInstallation.Established(ConfigurationWithNoItemTypes());
        configuration.IncludeMovies = true;
        configuration.EnableParentalRating = false;
        configuration.EnableAudioLanguages = false;
        configuration.EnableSubtitleLanguages = false;
        configuration.EnableExistingTagsAsKeywords = false;
        configuration.Installation!.Generation!.AuthorizedItemTypes = ["Movie"];
        return configuration;
    }

    private sealed class RecordingRunProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }
}
