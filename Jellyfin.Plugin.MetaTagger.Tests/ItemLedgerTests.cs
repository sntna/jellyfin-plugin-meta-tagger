using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

[CollectionDefinition(nameof(MetaTaggerRunnerTests.ItemLedgerAllocationTests), DisableParallelization = true)]
public sealed class ItemLedgerAllocationCollection;

public sealed partial class MetaTaggerRunnerTests
{
    [Fact]
    public async Task ItemApply_UnreadableLedgerReturnsPreviewWithoutGrantingOrReplacingRecords()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var host = new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]);
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "meta-tagger-state.json");
        await File.WriteAllTextAsync(path, "{ interrupted");

        var summary = await CreateRunner(host).ApplyItemAsync(item.Id, CancellationToken.None);

        Assert.Equal("Preview fallback", summary.Outcome);
        Assert.True(summary.PreviewOnly);
        Assert.Equal(1, summary.EstimatedWrites);
        Assert.Empty(host.UpdateAttempts);
        Assert.Empty(host.CurrentConfiguration.Installation!.Generation!.AuthorizedItemIds!);
        Assert.Equal("{ interrupted", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ItemApply_AppendsToExistingLedgerWithoutReplacingSnapshot()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveAsync(new(), CancellationToken.None);
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), store);

        await runner.ApplyItemAsync(item.Id, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_directory, "meta-tagger-state.json.bak")));
        var saved = await new MetaTaggerStateStore(_directory).LoadAsync(CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], saved.Items[item.Id.ToString("N")].LastAppliedTags);
    }

    [Fact]
    public async Task ItemLedger_SecondInspectionUsesTheParsedEntryWithoutReopeningTheFile()
    {
        var item = new Movie { Id = Guid.NewGuid() };
        var store = new MetaTaggerStateStore(_directory);
        await RecordGeneratedTags(store, item, "meta:genre:drama");
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), store);

        var first = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], first.MissingRecordedTags);

        using var exclusive = new LedgerWriteConflict(_directory);
        exclusive.Acquire();
        var second = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], second.MissingRecordedTags);
    }

    [Fact]
    public async Task ItemLedger_PreviewReusesInspectionAndExcludesRecordedSeriesKeywords()
    {
        var series = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Tags = ["old", "favorite"] };
        var episode = new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid() };
        var host = new InMemoryMetaTaggerHost(new PluginConfiguration
        {
            IncludeEpisodes = true, IncludeParentSeriesMetadataOnEpisodes = true, EnableExistingTagsAsKeywords = true
        }, [episode, series]);
        var store = new MetaTaggerStateStore(_directory);
        var state = new MetaTaggerState();
        state.Items[series.Id.ToString("N")] = new MetaTaggerStateItem { LastAppliedTags = ["old"] };
        await store.SaveAsync(state, CancellationToken.None);
        var runner = CreateRunner(host, store, projection: new MetadataProjectionService(_ => series));
        await runner.InspectItemAsync(series.Id, null, CancellationToken.None);

        using var exclusive = new LedgerWriteConflict(_directory);
        exclusive.Acquire();
        var preview = await runner.PreviewItemAsync(episode.Id, CancellationToken.None);

        Assert.Equal(["meta:keyword:favorite"], preview.GeneratedTags);
    }

    [Fact]
    public async Task ItemLedger_SaveReplacesCachedTagsEvenWhenSizeAndTimestampMatch()
    {
        var item = new Movie { Id = Guid.NewGuid() };
        await RecordGeneratedTags(new MetaTaggerStateStore(_directory), item, "meta:genre:drama");
        var path = Path.Combine(_directory, "meta-tagger-state.json");
        var timestamp = File.GetLastWriteTimeUtc(path);
        var store = new MetaTaggerStateStore(_directory, new StateSavedAction(() => File.SetLastWriteTimeUtc(path, timestamp)));
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), store);
        var first = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], first.MissingRecordedTags);

        await RecordGeneratedTags(store, item, "meta:genre:music");
        var afterSave = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:music"], afterSave.MissingRecordedTags);

        using var exclusive = new LedgerWriteConflict(_directory);
        exclusive.Acquire();
        var repeated = await runner.InspectItemAsync(item.Id, new PluginConfiguration(), CancellationToken.None);
        Assert.Equal(["meta:genre:music"], repeated.MissingRecordedTags);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItemLedger_InspectionRefreshesAfterCheckpoint(bool anotherStore)
    {
        var item = new Movie { Id = Guid.NewGuid() };
        var store = new MetaTaggerStateStore(_directory);
        await RecordGeneratedTags(store, item, "meta:genre:drama");
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), store);
        var writer = anotherStore ? new MetaTaggerStateStore(_directory) : store;
        var cycle = await writer.BeginCycleAsync(false, CancellationToken.None);
        await cycle.StartItemAsync(item.Id.ToString("N"), CancellationToken.None);
        var first = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], first.MissingRecordedTags);

        var key = item.Id.ToString("N");
        var entry = new MetaTaggerStateItem { ItemId = key, LastAppliedTags = ["meta:genre:action"] };
        await cycle.CommitAsync(entry, true, CancellationToken.None);
        var afterCheckpoint = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:action"], afterCheckpoint.MissingRecordedTags);

        using var exclusive = new LedgerWriteConflict(_directory);
        exclusive.Acquire();
        var repeated = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:action"], repeated.MissingRecordedTags);
    }

    [Fact]
    public async Task ItemLedger_FailedApplyCheckpointLeavesNewTagsUnownedOnRepeatedInspection()
    {
        var item = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var host = new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]);
        var runner = CreateRunner(host, new MetaTaggerStateStore(_directory));
        using (var conflict = new LedgerWriteConflict(_directory))
        {
            host.AfterWrite = conflict.Acquire;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => runner.ApplyItemAsync(item.Id, CancellationToken.None));
            Assert.IsType<IOException>(error.InnerException);
        }

        var inspection = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], inspection.PreservedTags);
        Assert.Empty(inspection.OwnedTags);

        using var exclusive = new LedgerWriteConflict(_directory);
        exclusive.Acquire();
        var repeated = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], repeated.PreservedTags);
        Assert.Empty(repeated.OwnedTags);
    }

    [Fact]
    public async Task ItemLedger_BackupRecoveryDiscardsThePreviousSnapshot()
    {
        var item = new Movie { Id = Guid.NewGuid() };
        var store = new MetaTaggerStateStore(_directory);
        await RecordGeneratedTags(store, item, "meta:genre:drama");
        await RecordGeneratedTags(store, item, "meta:genre:music");
        var runner = CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), store);
        var first = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:music"], first.MissingRecordedTags);

        var path = Path.Combine(_directory, "meta-tagger-state.json");
        var timestamp = File.GetLastWriteTimeUtc(path);
        File.Delete(path);
        var recovered = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], recovered.Items[item.Id.ToString("N")].LastAppliedTags);

        // A run loads the restored primary before the next inspection.
        File.Move(path + ".bak", path);
        File.SetLastWriteTimeUtc(path, timestamp);
        await store.LoadAsync(CancellationToken.None);
        var restored = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], restored.MissingRecordedTags);

        using var exclusive = new LedgerWriteConflict(_directory);
        exclusive.Acquire();
        var repeated = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
        Assert.Equal(["meta:genre:drama"], repeated.MissingRecordedTags);
    }

    [Collection(nameof(ItemLedgerAllocationTests))]
    public sealed class ItemLedgerAllocationTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        [Fact]
        public async Task SecondInspectionOfTenThousandEntriesAllocatesLessThanOneMegabyte()
        {
            using var fixture = new MetaTaggerRunnerTests();
            var item = new Movie { Id = Guid.NewGuid() };
            var store = new MetaTaggerStateStore(fixture._directory);
            var state = new MetaTaggerState();
            foreach (var id in Enumerable.Range(1, 9_999).Select(i => i.ToString("x32")).Append(item.Id.ToString("N")))
            {
                state.Items[id] = new MetaTaggerStateItem { ItemId = id, LastAppliedTags = ["meta:genre:drama"] };
            }
            await store.SaveAsync(state, CancellationToken.None);
            var runner = fixture.CreateRunner(new InMemoryMetaTaggerHost(new PluginConfiguration(), [item]), store);
            await runner.InspectItemAsync(item.Id, null, CancellationToken.None);

            var before = GC.GetTotalAllocatedBytes(precise: true);
            var inspection = await runner.InspectItemAsync(item.Id, null, CancellationToken.None);
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

            output.WriteLine($"Second inspection of 10,000 entries allocated {allocated:N0} bytes.");
            Assert.Equal(["meta:genre:drama"], inspection.MissingRecordedTags);
            Assert.InRange(allocated, 0, 999_999);
        }
    }
}
