using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.MetaTagger.Tests;

[CollectionDefinition(nameof(RunHistoryAllocationTests), DisableParallelization = true)]
public sealed class RunHistoryAllocationCollection;

[Collection(nameof(RunHistoryAllocationTests))]
public sealed class RunHistoryAllocationTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public void AddItem_StopsAllocatingAtTheRetainedRowLimit()
    {
        const int rowLimit = 1000;
        const int batches = 10;
        var item = new MetaTaggerRunItem { Name = new string('x', 1024) };
        var runs = Enumerable.Range(0, batches)
            .Select(_ => new MetaTaggerRunRecord { Items = new List<MetaTaggerRunItem>(rowLimit) })
            .ToArray();
        new MetaTaggerRunRecord().AddItem(item); // Warm up the JSON serializer.

        var admitted = MeasureAllocations(runs, item, rowLimit);
        Assert.All(runs, run =>
        {
            Assert.Equal(rowLimit, run.Items.Count);
            Assert.False(run.DetailsTruncated);
        });

        var omitted = MeasureAllocations(runs, item, rowLimit);
        output.WriteLine($"{batches * rowLimit:N0} identical calls: {admitted:N0} bytes before the cap, {omitted:N0} bytes after it.");
        Assert.All(runs, run =>
        {
            Assert.Equal(rowLimit, run.Items.Count);
            Assert.True(run.DetailsTruncated);
        });
        Assert.Equal(0, omitted);
    }

    [Fact]
    public async Task SaveRunAsync_PublishesBoundedDetailsAndIndexWithoutCloningItemPayloads()
    {
        var store = new MetaTaggerStateStore(_directory);
        var run = new MetaTaggerRunRecord { DetailVersion = 1, RecordedRules = new() { ["Item limit"] = "0" } };
        await store.SaveRunAsync(run, CancellationToken.None);
        run.Outcome = "Completed";
        run.PublicationRevision = 2;
        run.Summary.ItemsScanned = 1001;
        run.Summary.PreviewChangesExportPath = "/generated/last-preview-changes.json";
        var name = new string('x', 4096);
        // Supply the rows directly to exercise the store's bounds, without AddItem on input.
        run.Items = Enumerable.Range(1, 1001).Select(i => new MetaTaggerRunItem
        {
            ItemId = i.ToString(), Name = name, AddedTags = ["meta:genre:drama"]
        }).ToList();

        // Publication crosses async I/O, so measure process allocations in a serial collection.
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await store.SaveRunAsync(run, CancellationToken.None);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        output.WriteLine($"Publishing 1,000 retained rows allocated {allocated:N0} bytes.");

        var reopened = new MetaTaggerStateStore(_directory);
        var index = Assert.Single(await reopened.LoadRunsAsync(CancellationToken.None));
        var detail = (await reopened.LoadRunAsync(run.RunId, CancellationToken.None))!;
        Assert.Empty(index.Items);
        Assert.Equal(1001, index.Summary.ItemsScanned);
        Assert.Equal(2, index.PublicationRevision);
        Assert.Equal(2, detail.PublicationRevision);
        Assert.True(index.DetailsTruncated);
        Assert.True(detail.DetailsTruncated);
        Assert.True(detail.DetailsAvailable);
        Assert.Equal(1000, detail.Items.Count);
        Assert.Equal("1000", detail.Items[^1].ItemId);
        Assert.Equal(name, detail.Items[^1].Name);
        Assert.Equal("0", detail.RecordedRules!["Item limit"]);
        Assert.Null(index.Summary.PreviewChangesExportPath);
        Assert.Null(detail.Summary.PreviewChangesExportPath);
        Assert.Equal("/generated/last-preview-changes.json", run.Summary.PreviewChangesExportPath);
        Assert.Equal(1001, run.Items.Count);
        // Allow overhead for sizing each admitted row and streaming the detail to disk.
        Assert.InRange(allocated, 1, 12 * 1024 * 1024);
    }

    private static long MeasureAllocations(MetaTaggerRunRecord[] runs, MetaTaggerRunItem item, int count)
    {
        var start = GC.GetTotalAllocatedBytes(precise: true);
        foreach (var run in runs)
        {
            for (var index = 0; index < count; index++)
            {
                run.AddItem(item);
            }
        }
        return GC.GetTotalAllocatedBytes(precise: true) - start;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }
}
