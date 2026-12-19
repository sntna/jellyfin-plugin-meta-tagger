using Jellyfin.Plugin.MetaTagger;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

// The dashboard renders these decisions; it no longer derives them from stored outcome strings.
public sealed class RunViewTests : IDisposable
{
    private const string Library = "Configured item types across all libraries";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("Running", "Running", "neutral", "neutral")]
    [InlineData("Completed", "Completed", "positive", "neutral")]
    [InlineData("Budget limited", "Run limit reached", "warning", "warning")]
    [InlineData("Partial failure", "Some items failed", "negative", "error")]
    [InlineData("Cancelled", "Stopped", "warning", "warning")]
    [InlineData("Failed", "Failed", "negative", "error")]
    [InlineData("Uncertain", "Update not confirmed", "negative", "error")]
    [InlineData("Interrupted", "Interrupted", "warning", "warning")]
    [InlineData("Baseline unavailable", "Baseline unavailable", "warning", "warning")]
    [InlineData("Skipped: cooldown", "Skipped: cooldown", "neutral", "neutral")]
    [InlineData("Disabled", "Tagging is off", "neutral", "neutral")]
    [InlineData("No item types selected", "No item types selected", "warning", "neutral")]
    [InlineData("Run in progress", "Run in progress", "warning", "warning")]
    [InlineData("Preview fallback", "No tags changed; plugin tag records unavailable", "warning", "error")]
    [InlineData("Legacy summary", "Imported run summary", "warning", "neutral")]
    [InlineData("InvalidSettings", "Invalid settings", "negative", "error")]
    [InlineData("Protected", "Skipped: protected", "neutral", "neutral")]
    [InlineData("OutOfScope", "Item type not selected", "neutral", "neutral")]
    [InlineData("Unavailable", "Unavailable", "negative", "error")]
    [InlineData("InstallationUnavailable", "InstallationUnavailable", "warning", "neutral")]
    public async Task RunView_LabelsAndTonesEachRunOutcome(string outcome, string label, string outcomeTone, string tone)
    {
        var view = await ListedAsync(Run(outcome));

        Assert.Equal(label, view.OutcomeLabel);
        Assert.Equal(outcomeTone, view.OutcomeTone);
        Assert.Equal(tone, view.Tone);
        Assert.Equal(label, view.Summary.OutcomeLabel);
    }

    [Theory]
    [InlineData("Changes", "Tag differences", "neutral")]
    [InlineData("Applied", "Updated", "positive")]
    [InlineData("Up to date", "No tag differences", "positive")]
    [InlineData("Protected", "Skipped: protected", "neutral")]
    [InlineData("Not checked", "Not checked", "neutral")]
    [InlineData("Failed", "Failed", "negative")]
    [InlineData("Uncertain", "Update not confirmed", "negative")]
    public async Task RunDetail_LabelsAndTonesEachItemOutcome(string outcome, string label, string tone)
    {
        var run = Run("Completed");
        run.AddItem(new MetaTaggerRunItem { Name = "Movie", Outcome = outcome });

        var item = Assert.Single((await DetailAsync(run)).Items);

        Assert.Equal(label, item.OutcomeLabel);
        Assert.Equal(tone, item.OutcomeTone);
    }

    [Fact]
    public async Task RunView_FailuresMakeACompletedRunAnError()
    {
        var view = await ListedAsync(Run("Completed", summary: new MetaTaggerRunSummary { Failures = 1 }));

        Assert.Equal("error", view.Tone);
        Assert.Equal("positive", view.OutcomeTone);
    }

    [Fact]
    public async Task RunView_ARunLimitMakesACompletedRunAWarningAndLabelsTheLimit()
    {
        var view = await ListedAsync(Run("Completed",
            summary: new MetaTaggerRunSummary { BudgetLimitReached = true, BudgetLimitReason = "max-items" }));

        Assert.Equal("warning", view.Tone);
        Assert.Equal("maximum items checked", view.Summary.RunLimitLabel);
    }

    [Theory]
    [InlineData("Preview", Library, "Preview tag changes", "Selected item types across all libraries")]
    [InlineData("Apply", "Entire library", "Apply tag changes", "All libraries")]
    [InlineData("Cleanup preview", "0123456789abcdef0123456789abcdef", "Preview tag removal", "One item")]
    [InlineData("Cleanup apply", "01234567-89ab-cdef-0123-456789abcdef", "Remove plugin tags", "One item")]
    [InlineData("Automatic run", "Scope unavailable in legacy summary", "Automatic run", "Scope unavailable in legacy summary")]
    [InlineData("Apply", "", "Apply tag changes", "Item selection unavailable")]
    public async Task RunView_LabelsOperationAndScope(string operation, string scope, string operationLabel, string scopeLabel)
    {
        var view = await ListedAsync(Run("Completed", operation, scope));

        Assert.Equal(operationLabel, view.OperationLabel);
        Assert.Equal(scopeLabel, view.ScopeLabel);
    }

    [Theory]
    // A run limit names how to continue.
    [InlineData("Cleanup apply", "ExplicitOptions", "Entire library", "Budget limited", true, "NotCaptured", "None", "RunLimitCleanup")]
    [InlineData("Cleanup preview", "ExplicitOptions", "0123456789abcdef0123456789abcdef", "Budget limited", true, "NotCaptured", "None", "RunLimitCleanup")]
    [InlineData("Apply", "Dashboard", Library, "Budget limited", true, "NotCaptured", "None", "RunLimitBackfill")]
    [InlineData("Apply", "MetaTaggerApplyTags", Library, "Budget limited", true, "NotCaptured", "None", "RunLimitBackfill")]
    [InlineData("Apply", "ExplicitOptions", Library, "Budget limited", true, "Incomplete", "None", "RunLimitBackfill")]
    [InlineData("Apply", "Dashboard", "0123456789abcdef0123456789abcdef", "Budget limited", true, "NotCaptured", "None", "RunLimitBackfill")]
    [InlineData("Apply", "PostScan", Library, "Budget limited", true, "NotCaptured", "None", "RunLimitContinue")]
    [InlineData("Apply", "DefaultScheduled", Library, "Budget limited", true, "Incomplete", "None", "RunLimitContinue")]
    [InlineData("Apply", "Dashboard", Library, "Budget limited", true, "Complete", "None", "RunLimitContinue")]
    [InlineData("Apply", "Dashboard", Library, "Budget limited", true, "NotCaptured", "Item types", "RunLimitContinue")]
    [InlineData("Preview", "Dashboard", Library, "Budget limited", true, "NotCaptured", "None", "RunLimitContinue")]
    [InlineData("Preview", "MetaTaggerPreviewTags", "Entire library", "Budget limited", true, "Complete", "None", "RunLimitContinue")]
    [InlineData("Apply", "Dashboard", "0123456789abcdef0123456789abcdef", "Budget limited", true, "Complete", "None", "RunLimitItem")]
    // An outcome names the next step.
    [InlineData("Automatic run", "PostScan", Library, "Skipped: cooldown", false, "Complete", "None", "CooldownSkipped")]
    [InlineData("Apply", "Dashboard", Library, "Disabled", false, "Complete", "None", "TaggingOff")]
    [InlineData("Apply", "Dashboard", Library, "No item types selected", false, "Complete", "None", "NoItemTypes")]
    [InlineData("Apply", "Dashboard", Library, "Baseline unavailable", false, "Unavailable", "None", "BaselineUnavailable")]
    [InlineData("Apply", "Dashboard", Library, "Partial failure", false, "Complete", "None", "PartialFailure")]
    [InlineData("Apply", "Dashboard", Library, "Failed", false, "Complete", "None", "Failed")]
    [InlineData("Preview", "Dashboard", Library, "Interrupted", false, "Complete", "None", "Interrupted")]
    [InlineData("Cleanup preview", "ExplicitOptions", "Entire library", "Preview fallback", false, "NotCaptured", "None", "PreviewFallback")]
    [InlineData("Apply", "Dashboard", Library, "Uncertain", false, "Complete", "None", "Uncertain")]
    [InlineData("Cleanup apply", "ExplicitOptions", "Entire library", "Uncertain", true, "NotCaptured", "None", "RunLimitCleanup,Uncertain")]
    [InlineData("Apply", "Dashboard", Library, "Completed", false, "Complete", "None", "")]
    [InlineData("Apply", "Dashboard", Library, "Cancelled", false, "NotCaptured", "None", "")]
    public async Task RunView_GuidanceCodesNameTheNextStep(string operation, string invocation, string scope, string outcome,
        bool limited, string baseline, string authorization, string expected)
    {
        var summary = new MetaTaggerRunSummary
        {
            BudgetLimitReached = limited, BaselineStatus = baseline, BackfillAuthorization = authorization
        };

        var view = await ListedAsync(Run(outcome, operation, scope, invocation, summary));

        Assert.Equal(expected, string.Join(',', view.Guidance));
    }

    [Theory]
    [InlineData("Running", "Running")]
    [InlineData("Cancelled", "Stopped")]
    [InlineData("Interrupted", "Incomplete")]
    [InlineData("Failed", "Incomplete")]
    [InlineData("Partial failure", "Incomplete")]
    [InlineData("Completed", null)]
    [InlineData("Budget limited", null)]
    [InlineData("Uncertain", null)]
    public async Task RunView_NamesWhetherTheRunIsIncomplete(string outcome, string? expected)
    {
        var view = await ListedAsync(Run(outcome));

        Assert.Equal(expected, view.Incomplete);
    }

    [Theory]
    [InlineData("Proposal", "NotApplicable", "Changes", "Preview proposal. No tags changed.", "Planned")]
    [InlineData("NotAttempted", "NotApplicable", "Protected", "No tag update attempted.", "Planned")]
    [InlineData("Confirmed", "Confirmed", "Applied", "Tag update confirmed. Plugin tag records confirmed.", "Saved")]
    [InlineData("Confirmed", "Unconfirmed", "Uncertain", "Tag update confirmed. Plugin tag records could not be confirmed.", "Saved")]
    [InlineData("Unconfirmed", "NotApplicable", "Failed", "Tag update attempted; completion unconfirmed. Inspect the item before retrying.", "Attempted")]
    [InlineData("Unavailable", "Unavailable", "Applied", "Write confirmation detail is unavailable for this older item result.", "Planned")]
    [InlineData(null, null, "Applied", "Write confirmation detail is unavailable for this older item result.", "Saved")]
    public async Task RunDetail_DescribesEachItemWrite(string? write, string? ownership, string outcome, string label, string changes)
    {
        var run = Run("Completed", "Apply");
        run.AddItem(new MetaTaggerRunItem { Name = "Movie", Outcome = outcome, WriteOutcome = write!, OwnershipOutcome = ownership! });

        var item = Assert.Single((await DetailAsync(run)).Items);

        Assert.Equal(label, item.WriteLabel);
        Assert.Equal(changes, item.TagChanges);
    }

    [Theory]
    [InlineData("Preview", Library, "Incremental", true)]
    [InlineData("Preview", Library, "FullScan", true)]
    [InlineData("Preview", Library, "RebuildTrackingLedger", false)]
    [InlineData("Preview", "0123456789abcdef0123456789abcdef", "ItemGeneration", false)]
    [InlineData("Cleanup preview", "Entire library", "ClearGeneratedTags", false)]
    [InlineData("Apply", Library, "Incremental", false)]
    public async Task RunView_MarksTheLibraryPreviewThatSuppliesItemResults(string operation, string scope, string mode, bool expected)
    {
        var view = await ListedAsync(Run("Completed", operation, scope, summary: new MetaTaggerRunSummary { RunMode = mode }));

        Assert.Equal(expected, view.LibraryPreview);
    }

    [Fact]
    public async Task RunDetail_AtThePublicationTheIndexStillHolds_AnswersUnchangedWithoutReadingDetails()
    {
        var (store, controller) = Create();
        var run = Run("Completed");
        run.AddItem(new MetaTaggerRunItem { Name = "Movie", Outcome = "Changes" });
        await store.SaveRunAsync(run, CancellationToken.None);
        var seen = (await controller.GetRunAsync(run.RunId, null, CancellationToken.None)).Value!;
        // Reading the detail file now would report missing details.
        File.Delete(DetailPath(run.RunId));

        var answer = (await controller.GetRunAsync(run.RunId, seen.PublicationRevision, CancellationToken.None)).Value!;

        Assert.True(answer.Unchanged);
        Assert.True(answer.DetailsAvailable);
        Assert.Empty(answer.Items);
        Assert.Equal(seen.PublicationRevision, answer.PublicationRevision);
    }

    [Fact]
    public async Task RunDetail_AtAnOlderPublication_ReadsTheCurrentDetails()
    {
        var (store, controller) = Create();
        var run = Run("Completed");
        run.AddItem(new MetaTaggerRunItem { Name = "Movie", Outcome = "Changes" });
        await store.SaveRunAsync(run, CancellationToken.None);

        var answer = (await controller.GetRunAsync(run.RunId, run.PublicationRevision - 1, CancellationToken.None)).Value!;

        Assert.False(answer.Unchanged);
        Assert.Equal("Movie", Assert.Single(answer.Items).Name);
    }

    [Fact]
    public async Task RunDetail_ARunningPublicationNoLongerActive_IsNotUnchanged()
    {
        var run = Run("Running");
        await new MetaTaggerStateStore(_directory).SaveRunAsync(run, CancellationToken.None);
        // A restarted server no longer runs it, so the same publication now reads as interrupted.
        var (_, controller) = Create();

        var answer = (await controller.GetRunAsync(run.RunId, run.PublicationRevision, CancellationToken.None)).Value!;

        Assert.False(answer.Unchanged);
        Assert.Equal("Interrupted", answer.Outcome);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }

    private static MetaTaggerRunRecord Run(string outcome, string operation = "Preview", string scope = Library,
        string invocation = "Dashboard", MetaTaggerRunSummary? summary = null)
    {
        summary ??= new MetaTaggerRunSummary();
        summary.Outcome = outcome;
        return new MetaTaggerRunRecord
        {
            RunId = summary.RunId, Operation = operation, Scope = scope, Invocation = invocation,
            Outcome = outcome, Summary = summary, DetailVersion = 1, PublicationRevision = 1
        };
    }

    private async Task<MetaTaggerRunView> ListedAsync(MetaTaggerRunRecord run)
    {
        var (store, controller) = Create();
        await store.SaveRunAsync(run, CancellationToken.None);
        return Assert.Single(await controller.GetRunsAsync(CancellationToken.None));
    }

    private async Task<MetaTaggerRunView> DetailAsync(MetaTaggerRunRecord run)
    {
        var (store, controller) = Create();
        await store.SaveRunAsync(run, CancellationToken.None);
        return (await controller.GetRunAsync(run.RunId, null, CancellationToken.None)).Value!;
    }

    private string DetailPath(Guid runId) => Path.Combine(_directory, "runs", runId.ToString("N") + ".json");

    private (MetaTaggerStateStore Store, MetaTaggerDashboardController Controller) Create()
    {
        var store = new MetaTaggerStateStore(_directory);
        // History views must not depend on the settings saved now.
        return (store, new MetaTaggerDashboardController(store,
            () => throw new InvalidOperationException("Run views must not read current settings.")));
    }
}
