using System.Runtime.CompilerServices;
using System.Text.Json;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.MetaTagger;
using Jellyfin.Plugin.MetaTagger.Configuration;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

// The dashboard's Node tests load these files as their fixtures. Each one is a view serialized the
// way Jellyfin serializes controller responses, so a change to a view's JSON must update its example.
public sealed class ViewExampleTests : IDisposable
{
    private const string Revision = "revision";
    private static readonly Guid RunId = Guid.Parse("8f2c9d4e-1a3b-4c5d-9e6f-7a8b9c0d1e2f");
    private static readonly DateTimeOffset Started = new(2026, 9, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Jellyfin = new(JsonDefaults.PascalCaseOptions) { WriteIndented = true };
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RunListExample_MatchesTheSerializedView()
    {
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveRunAsync(Run(), CancellationToken.None);

        var runs = await Controller(store).GetRunsAsync(CancellationToken.None);

        AssertExample("runs.json", runs);
    }

    [Fact]
    public async Task RunDetailExample_MatchesTheSerializedView()
    {
        var store = new MetaTaggerStateStore(_directory);
        await store.SaveRunAsync(Run(), CancellationToken.None);

        var detail = await Controller(store).GetRunAsync(RunId, null, CancellationToken.None);

        AssertExample("run-detail.json", detail.Value);
    }

    [Fact]
    public async Task ReviewExample_MatchesTheSerializedView()
    {
        var store = new MetaTaggerStateStore(_directory);
        MetaTaggerPreviewChange[] changes = [Change()];
        var summary = Summary();
        summary.PreviewChangesExported = 1;
        summary.PreviewChangesChecksum = MetaTaggerPreviewChangeChecksum.Compute(changes);
        summary.PreviewChangesExportPath = await store.SavePreviewChangesAsync(changes, CancellationToken.None);
        await store.SaveSummaryAsync(summary, CancellationToken.None);

        var review = await Controller(store).GetLatestPreviewAsync(CancellationToken.None);

        AssertExample("review.json", review);
    }

    [Fact]
    public void RunStatusExample_MatchesTheSerializedView()
    {
        var summary = Summary();
        summary.PreviewOnly = false;
        summary.WritesApplied = 1;

        var status = new MetaTaggerRunStatus
        {
            RunId = RunId, Invocation = "Dashboard", State = "Completed", ItemsScanned = 2, WritesApplied = 1,
            ScopeLabel = MetaTaggerRunSummaryFormatter.ScopeLabel(MetaTaggerRunSummaryFormatter.LibraryScope),
            Guidance = MetaTaggerRunRules.Guidance("Apply", "Dashboard", MetaTaggerRunSummaryFormatter.LibraryScope, summary.Outcome, summary),
            Summary = new MetaTaggerRunSummaryView(summary)
        };

        AssertExample("run-status.json", status);
    }

    [Fact]
    public void CleanupPreviewExample_MatchesTheSerializedView()
    {
        var summary = Summary();
        summary.RunMode = "ClearGeneratedTags";
        summary.Invocation = "ExplicitOptions";

        var preview = new MetaTaggerCleanupPreviewView
        {
            Token = "cleanup-token", Summary = new MetaTaggerRunSummaryView(summary),
            Changes = [new MetaTaggerPreviewChange { ItemId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", ItemName = "Example movie", ItemType = "Movie", RemovedTags = ["meta:genre:drama"] }]
        };

        AssertExample("cleanup-preview.json", preview);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }

    private static MetaTaggerDashboardController Controller(MetaTaggerStateStore store)
        => new(store, () => new PluginConfiguration { ConfigurationRevision = Revision });

    private static MetaTaggerRunSummary Summary() => new()
    {
        RunId = RunId, Invocation = "Dashboard", Outcome = "Completed", ConfigurationRevision = Revision,
        LastRunUtc = Started, RunMode = "Incremental", ItemsScanned = 2, ItemsProcessed = 2, ItemsChanged = 1,
        TagsAdded = 1, EstimatedWrites = 1, PreviewOnly = true, BaselineStatus = "Complete", BaselineItemCount = 2,
        EligibilityRevision = 1, ElapsedMilliseconds = 1250
    };

    private static MetaTaggerPreviewChange Change() => new()
    {
        ItemId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", ItemName = "Example movie", ItemType = "Movie", AddedTags = ["meta:genre:drama"]
    };

    private static MetaTaggerRunRecord Run()
    {
        var record = new MetaTaggerRunRecord
        {
            RunId = RunId, Operation = "Preview", Invocation = "Dashboard", Scope = MetaTaggerRunSummaryFormatter.LibraryScope,
            ItemTypes = ["Movie"], DetailVersion = 1, RecordedRules = new() { ["Metadata sources"] = "Genres" },
            PublicationRevision = 3, ConfigurationRevision = Revision, StartedUtc = Started, EndedUtc = Started.AddMinutes(1),
            Outcome = "Completed", Summary = Summary()
        };
        record.AddItem(new MetaTaggerRunItem
        {
            ItemId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Name = "Example movie", ItemType = "Movie", Outcome = "Changes",
            WriteOutcome = "Proposal", OwnershipOutcome = "NotApplicable", KeptTags = ["Favorites"], AddedTags = ["meta:genre:drama"],
            SourceExplanations = [new MetaTaggerSourceExplanation
            {
                Source = "genre", Status = SourceExplanationStatus.Generated, Reason = "Generated from recorded genres.", Tags = ["meta:genre:drama"]
            }]
        });
        record.AddItem(new MetaTaggerRunItem
        {
            ItemId = "1b2c3d4e5f60718293a4b5c6d7e8f90a", Name = "Unchanged movie", ItemType = "Movie", Outcome = "Up to date",
            WriteOutcome = "Proposal", OwnershipOutcome = "NotApplicable", KeptTags = ["meta:genre:comedy"]
        });
        return record;
    }

    private static void AssertExample<T>(string name, T view, [CallerFilePath] string source = "")
    {
        var expected = File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "ViewExamples", name)).ReplaceLineEndings("\n");

        Assert.Equal(expected, JsonSerializer.Serialize(view, Jellyfin).ReplaceLineEndings("\n") + "\n");
    }
}
