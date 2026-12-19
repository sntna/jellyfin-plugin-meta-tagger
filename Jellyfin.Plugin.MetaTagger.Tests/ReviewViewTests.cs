using Jellyfin.Plugin.MetaTagger;
using Jellyfin.Plugin.MetaTagger.Configuration;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

// The server chooses which Preview the Review tab shows: the latest summary with its export
// (direct), or the latest library Preview retained in run history (recorded).
public sealed class ReviewViewTests : IDisposable
{
    private const string Revision = "saved-revision";
    private static readonly DateTimeOffset Earlier = new(2026, 9, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = new(2026, 9, 14, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_ShowsTheNewerDirectPreviewWhicheverSourceWasWrittenFirst(bool directFirst)
    {
        var store = new MetaTaggerStateStore(_directory);
        var direct = Direct(Later, "Direct movie");
        var recorded = Recorded(Earlier, "Recorded movie");
        await WriteAsync(store, directFirst, direct, recorded);

        var review = await ReviewAsync(store);

        Assert.Equal("Direct", review.Source);
        Assert.Equal("Ready", review.Status);
        Assert.Equal(direct.Summary.RunId, review.Run!.RunId);
        Assert.Equal("Direct movie", Assert.Single(review.Changes).ItemName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_ShowsTheNewerRecordedPreviewWhicheverSourceWasWrittenFirst(bool directFirst)
    {
        var store = new MetaTaggerStateStore(_directory);
        var direct = Direct(Earlier, "Direct movie");
        var recorded = Recorded(Later, "Recorded movie");
        await WriteAsync(store, directFirst, direct, recorded);

        var review = await ReviewAsync(store);

        Assert.Equal("Recorded", review.Source);
        Assert.Equal("Ready", review.Status);
        Assert.Equal(recorded.RunId, review.Run!.RunId);
        Assert.Equal("Recorded movie", Assert.Single(review.Changes).ItemName);
        Assert.Equal(direct.Summary.RunId, review.Summary!.RunId);
    }

    [Fact]
    public async Task Review_ShowsTheDirectPreviewWhenHistoryRecordsTheSameRun()
    {
        var store = new MetaTaggerStateStore(_directory);
        var direct = Direct(Earlier, "Direct movie");
        await direct.SaveAsync(store);
        var recorded = Recorded(Earlier, "Recorded movie", direct.Summary.RunId);
        await store.SaveRunAsync(recorded, CancellationToken.None);

        var review = await ReviewAsync(store);

        Assert.Equal("Direct", review.Source);
        Assert.Equal("Direct movie", Assert.Single(review.Changes).ItemName);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("cleanup")]
    [InlineData("rebuild")]
    public async Task Review_FallsBackToTheRecordedPreviewAfterALaterRunThatIsNotAGenerationPreview(string latest)
    {
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveRunAsync(Recorded(Earlier, "Recorded movie"), CancellationToken.None);
        await store.SaveSummaryAsync(new MetaTaggerRunSummary
        {
            LastRunUtc = Later, ConfigurationRevision = Revision, PreviewOnly = latest != "apply",
            RunMode = latest switch { "cleanup" => "ClearGeneratedTags", "rebuild" => "RebuildTrackingLedger", _ => "Incremental" }
        }, CancellationToken.None);

        var review = await ReviewAsync(store);

        Assert.Equal("Recorded", review.Source);
        Assert.Equal("Recorded movie", Assert.Single(review.Changes).ItemName);
    }

    [Fact]
    public async Task Review_SkipsLaterHistoryThatIsNotALibraryGenerationPreview()
    {
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveRunAsync(Recorded(Earlier, "Recorded movie"), CancellationToken.None);
        await store.SaveRunAsync(Recorded(Later, "Rebuilt movie", mode: "RebuildTrackingLedger"), CancellationToken.None);
        await store.SaveRunAsync(Recorded(Later, "Item movie", scope: "0123456789abcdef0123456789abcdef"), CancellationToken.None);

        var review = await ReviewAsync(store);

        Assert.Equal("Recorded movie", Assert.Single(review.Changes).ItemName);
    }

    [Fact]
    public async Task Review_IsNoneWithoutAnyPreview()
    {
        var review = await ReviewAsync(new MetaTaggerStateStore(_directory));

        Assert.Equal("None", review.Source);
        Assert.Equal("None", review.Status);
        Assert.Null(review.Run);
        Assert.Equal("neutral", review.Tone);
    }

    [Fact]
    public async Task Review_MarksADirectPreviewWithOlderSettingsStale()
    {
        var store = new MetaTaggerStateStore(_directory);
        await Direct(Later, "Direct movie").SaveAsync(store);

        var review = await ReviewAsync(store, "newer-revision");

        Assert.Equal("Direct", review.Source);
        Assert.Equal("Stale", review.Status);
        Assert.Empty(review.Changes);
    }

    [Fact]
    public async Task Review_MarksARecordedPreviewWithOlderSettingsStale()
    {
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveRunAsync(Recorded(Later, "Recorded movie"), CancellationToken.None);

        var review = await ReviewAsync(store, "newer-revision");

        Assert.Equal("Recorded", review.Source);
        Assert.Equal("Stale", review.Status);
        Assert.Empty(review.Changes);
    }

    [Fact]
    public async Task Review_ReportsUnavailableRecordedDetails()
    {
        var store = new MetaTaggerStateStore(_directory);
        var recorded = Recorded(Later, "Recorded movie");
        await store.SaveRunAsync(recorded, CancellationToken.None);
        File.Delete(Path.Combine(_directory, "runs", recorded.RunId.ToString("N") + ".json"));

        var review = await ReviewAsync(store);

        Assert.Equal("Recorded", review.Source);
        Assert.Equal("DetailsUnavailable", review.Status);
        Assert.Empty(review.Changes);
    }

    [Theory]
    [InlineData(false, 0, "NoChanges", "neutral")]
    [InlineData(false, 3, "Unavailable", "neutral")]
    [InlineData(true, 0, "Unavailable", "warning")]
    public async Task Review_DistinguishesARecordedPreviewWithoutRetainedDifferences(bool truncated, int itemsChanged,
        string status, string tone)
    {
        var store = new MetaTaggerStateStore(_directory);
        var recorded = Recorded(Later, name: null);
        recorded.DetailsTruncated = truncated;
        recorded.Summary.ItemsChanged = itemsChanged;
        await store.SaveRunAsync(recorded, CancellationToken.None);

        var review = await ReviewAsync(store);

        Assert.Equal(status, review.Status);
        Assert.Equal(tone, review.Tone);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }

    private static async Task<MetaTaggerReviewView> ReviewAsync(MetaTaggerStateStore store, string revision = Revision)
        => await new MetaTaggerDashboardController(store, () => new PluginConfiguration { ConfigurationRevision = revision })
            .GetLatestPreviewAsync(CancellationToken.None);

    private static async Task WriteAsync(MetaTaggerStateStore store, bool directFirst, DirectPreview direct, MetaTaggerRunRecord recorded)
    {
        if (directFirst) { await direct.SaveAsync(store); }
        await store.SaveRunAsync(recorded, CancellationToken.None);
        if (!directFirst) { await direct.SaveAsync(store); }
    }

    private static DirectPreview Direct(DateTimeOffset when, string name)
    {
        MetaTaggerPreviewChange[] changes = [new() { ItemId = "direct", ItemName = name, AddedTags = ["meta:genre:drama"] }];
        return new DirectPreview(new MetaTaggerRunSummary
        {
            LastRunUtc = when, ConfigurationRevision = Revision, PreviewOnly = true, RunMode = "Incremental",
            Outcome = "Completed", ItemsChanged = 1, PreviewChangesExported = 1,
            PreviewChangesChecksum = MetaTaggerPreviewChangeChecksum.Compute(changes)
        }, changes);
    }

    private static MetaTaggerRunRecord Recorded(DateTimeOffset when, string? name, Guid? runId = null,
        string scope = "Configured item types across all libraries", string mode = "Incremental")
    {
        var summary = new MetaTaggerRunSummary
        {
            RunId = runId ?? Guid.NewGuid(), LastRunUtc = when, ConfigurationRevision = Revision, PreviewOnly = true,
            RunMode = mode, Outcome = "Completed", ItemsChanged = name is null ? 0 : 1
        };
        var record = new MetaTaggerRunRecord
        {
            RunId = summary.RunId, Operation = "Preview", Scope = scope, StartedUtc = when, Outcome = "Completed",
            ConfigurationRevision = Revision, Summary = summary, DetailVersion = 1, PublicationRevision = 2
        };
        record.AddItem(new MetaTaggerRunItem { ItemId = "unchanged", Name = "Unchanged movie", Outcome = "Up to date" });
        if (name is not null)
        {
            record.AddItem(new MetaTaggerRunItem { ItemId = "recorded", Name = name, Outcome = "Changes", PreviewRemovedTags = ["meta:year:2023"] });
        }
        return record;
    }

    private sealed record DirectPreview(MetaTaggerRunSummary Summary, MetaTaggerPreviewChange[] Changes)
    {
        internal async Task SaveAsync(MetaTaggerStateStore store)
        {
            Summary.PreviewChangesExportPath = await store.SavePreviewChangesAsync(Changes, CancellationToken.None);
            await store.SaveSummaryAsync(Summary, CancellationToken.None);
        }
    }
}
