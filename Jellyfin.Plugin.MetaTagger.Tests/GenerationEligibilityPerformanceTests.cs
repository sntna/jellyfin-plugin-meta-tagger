using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.MetaTagger.Tests;

[CollectionDefinition(nameof(GenerationEligibilityPerformanceTests), DisableParallelization = true)]
public sealed class GenerationAllocationCollection;

[Collection(nameof(GenerationEligibilityPerformanceTests))]
public sealed class GenerationEligibilityPerformanceTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generation_EligibilityIndexes_AreNotRebuiltForEveryItem(bool authorized)
    {
        const int count = 1000;
        var items = Enumerable.Range(1, count).Select(i => new Movie { Id = Guid.Parse(i.ToString("x32")) }).ToArray();
        var ids = items.Select(item => item.Id.ToString("N").ToUpperInvariant()).ToArray();
        using var store = new MetaTaggerStateStore(_directory);
        await store.SaveBaselineAsync(ids, CancellationToken.None);
        var installation = new InstallationState
        {
            Origin = InstallationOrigin.Fresh,
            Generation = TestInstallation.RecordBaseline(new GenerationState
            {
                Revision = 1, AuthorizedItemTypes = [], AuthorizedItemIds = authorized ? ids : []
            }, ids)
        };

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var snapshot = await GenerationPolicy.LoadAsync(store, installation, CancellationToken.None);
        // The process counter covers asynchronous snapshot loading and all 1,000 decisions.
        // Also isolate the synchronous loop from allocations on xUnit's reporting thread.
        _ = snapshot.Decide(items[0], null); // Warm up the runtime comparers.
        var decisions = GC.GetAllocatedBytesForCurrentThread();
        var eligible = 0;
        foreach (var item in items)
        {
            if (snapshot.Decide(item, null) == GenerationItemEligibility.Eligible) { eligible++; }
        }
        var loopBytes = GC.GetAllocatedBytesForCurrentThread() - decisions;
        var after = GC.GetTotalAllocatedBytes(precise: true);
        var single = GC.GetTotalAllocatedBytes(precise: true);
        var decision = snapshot.Decide(items[0], null);
        var singleBytes = GC.GetTotalAllocatedBytes(precise: true) - single;

        output.WriteLine($"Snapshot and decisions: {after - before} bytes. Decisions only: {loopBytes} bytes. Single decision: {singleBytes} bytes.");
        Assert.Equal(authorized ? count : 0, eligible);
        Assert.InRange(after - before, 1, 40_000_000);
        Assert.Equal(authorized ? GenerationItemEligibility.Eligible : GenerationItemEligibility.BackfillRequired, decision);
        Assert.Equal(0, singleBytes);
        Assert.Equal(0, loopBytes);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
