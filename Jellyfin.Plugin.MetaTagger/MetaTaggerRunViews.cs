using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MetaTagger;

// Dashboard responses built from stored runs when they are read. The page renders these
// decisions and labels; the stored run record and summary stay storage formats.

public sealed class MetaTaggerRunSummaryView(MetaTaggerRunSummary summary)
{
    public Guid RunId => summary.RunId;
    public string Invocation => summary.Invocation;
    public string Outcome => summary.Outcome;
    public string OutcomeLabel => MetaTaggerRunSummaryFormatter.OutcomeLabel(summary.Outcome);
    public string Tone => MetaTaggerRunRules.Tone(summary, summary.Outcome);
    public string? ConfigurationRevision => summary.ConfigurationRevision;
    public DateTimeOffset? LastRunUtc => summary.LastRunUtc;
    public string RunMode => summary.RunMode;
    public int ItemsScanned => summary.ItemsScanned;
    public int ItemsProcessed => summary.ItemsProcessed;
    public int ItemsSkippedBaseline => summary.ItemsSkippedBaseline;
    public int ItemsPreviewedBaseline => summary.ItemsPreviewedBaseline;
    public int ItemsSkippedEligibilityUnavailable => summary.ItemsSkippedEligibilityUnavailable;
    public string BackfillAuthorization => summary.BackfillAuthorization;
    public string[] AuthorizedItemTypes => summary.AuthorizedItemTypes;
    public string? AuthorizedItemId => summary.AuthorizedItemId;
    public string BaselineStatus => summary.BaselineStatus;
    public int? BaselineItemCount => summary.BaselineItemCount;
    public long EligibilityRevision => summary.EligibilityRevision;
    public int ItemsSkippedUnchanged => summary.ItemsSkippedUnchanged;
    public int ItemsSkippedManual => summary.ItemsSkippedManual;
    public int ItemsSkippedLocked => summary.ItemsSkippedLocked;
    public int ItemsChanged => summary.ItemsChanged;
    public int TagsAdded => summary.TagsAdded;
    public int TagsRemoved => summary.TagsRemoved;
    public int WritesApplied => summary.WritesApplied;
    public int EstimatedWrites => summary.EstimatedWrites;
    public int StaleTagsPreviewed => summary.StaleTagsPreviewed;
    public int LegacyTagsKept => summary.LegacyTagsKept;
    public int LegacyTagsClaimed => summary.LegacyTagsClaimed;
    public int Failures => summary.Failures;
    public bool PreviewOnly => summary.PreviewOnly;
    public bool BudgetLimitReached => summary.BudgetLimitReached;
    public string? BudgetLimitReason => summary.BudgetLimitReason;
    public string? RunLimitLabel => MetaTaggerRunSummaryFormatter.RunLimitLabel(summary.BudgetLimitReason);
    public int ItemsRemaining => summary.ItemsRemaining;
    public int LedgerEntriesPruned => summary.LedgerEntriesPruned;
    public int PreviewChangesExported => summary.PreviewChangesExported;
    public IReadOnlyDictionary<string, int> TagsAddedBySource => summary.TagsAddedBySource;
    public double ElapsedMilliseconds => summary.ElapsedMilliseconds;
}

public sealed class MetaTaggerRunView
{
    public Guid RunId { get; init; }
    public long PublicationRevision { get; init; }
    public string Operation { get; init; } = string.Empty;
    public string? OperationLabel { get; init; }
    public string Invocation { get; init; } = string.Empty;
    public string ScopeLabel { get; init; } = string.Empty;
    public string[] ItemTypes { get; init; } = [];
    // The latest library Preview of generated tags supplies item results to the Items tab.
    public bool LibraryPreview { get; init; }
    public string? ConfigurationRevision { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? EndedUtc { get; init; }
    public string Outcome { get; init; } = string.Empty;
    public string OutcomeLabel { get; init; } = string.Empty;
    public string OutcomeTone { get; init; } = string.Empty;
    public string Tone { get; init; } = string.Empty;
    public string? Incomplete { get; init; }
    public string[] Guidance { get; init; } = [];
    public string? FailureReason { get; init; }
    public int DetailVersion { get; init; }
    public IReadOnlyDictionary<string, string>? RecordedRules { get; init; }
    public bool DetailsAvailable { get; init; }
    public bool DetailsTruncated { get; init; }
    public string? DetailsUnavailableReason { get; init; }
    // True when the request named the publication the index still holds: no item details were read or sent.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unchanged { get; init; }
    public required MetaTaggerRunSummaryView Summary { get; init; }
    public IReadOnlyList<MetaTaggerRunItemView> Items { get; init; } = [];
}

public sealed class MetaTaggerRunItemView
{
    public string ItemId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ItemType { get; init; } = string.Empty;
    public string Outcome { get; init; } = string.Empty;
    public string OutcomeLabel { get; init; } = string.Empty;
    public string OutcomeTone { get; init; } = string.Empty;
    public string WriteLabel { get; init; } = string.Empty;
    // Saved, Attempted or Planned: whether the listed tag changes were confirmed, attempted, or only proposed.
    public string TagChanges { get; init; } = string.Empty;
    public string? Reason { get; init; }
    public IReadOnlyCollection<string> KeptTags { get; init; } = [];
    public IReadOnlyCollection<string> AddedTags { get; init; } = [];
    public IReadOnlyCollection<string> RemovedTags { get; init; } = [];
    public IReadOnlyCollection<string> PreviewRemovedTags { get; init; } = [];
    public IReadOnlyCollection<MetaTaggerSourceExplanation> SourceExplanations { get; init; } = [];
}

public sealed class MetaTaggerReviewView
{
    // None, Stale, Unavailable, DetailsUnavailable, NoChanges or Ready.
    public string Status { get; init; } = "None";
    // Direct for the latest summary and its export, Recorded for the latest library Preview in history.
    public string Source { get; init; } = "None";
    public string Tone { get; init; } = "neutral";
    // The latest run summary, whichever run saved it.
    public MetaTaggerRunSummaryView? Summary { get; init; }
    // The Preview the Review tab shows, without item details.
    public MetaTaggerRunView? Run { get; init; }
    public IReadOnlyCollection<MetaTaggerPreviewChange> Changes { get; init; } = [];
}

public sealed class MetaTaggerCleanupPreviewView
{
    public string? Token { get; init; }
    public IReadOnlyCollection<string> MissingRecordedTags { get; init; } = [];
    public Guid? ItemId { get; init; }
    public required MetaTaggerRunSummaryView Summary { get; init; }
    public IReadOnlyCollection<MetaTaggerPreviewChange> Changes { get; init; } = [];
}

internal static class MetaTaggerRunRules
{
    // Feedback tone: error, warning or neutral. Failures and run limits outweigh the outcome.
    internal static string Tone(MetaTaggerRunSummary summary, string? outcome)
        => summary.Failures > 0 || outcome is "Failed" or "Uncertain" or "Partial failure" or "Preview fallback"
                or "InvalidSettings" or "Unavailable" ? "error"
            : summary.BudgetLimitReached || outcome is "Cancelled" or "Interrupted" or "Budget limited"
                or GenerationPolicy.BaselineUnavailableOutcome or MetaTaggerRunner.RunInProgressOutcome or "RunInProgress" ? "warning"
            : "neutral";

    // Outcome chip tone: positive, negative, neutral or warning.
    internal static string OutcomeTone(string? outcome) => outcome switch
    {
        "Protected" or "Not checked" or "Disabled" or "Changes" or "Running" or "OutOfScope" or "Skipped: cooldown" => "neutral",
        "Completed" or "Applied" or "Up to date" => "positive",
        "Failed" or "Partial failure" or "Uncertain" or "InvalidSettings" or "Unavailable" => "negative",
        _ => "warning"
    };

    // Running, Stopped or Incomplete when a run may not have checked every item.
    internal static string? Incomplete(string? outcome) => outcome switch
    {
        "Running" => "Running",
        "Cancelled" => "Stopped",
        "Interrupted" or "Failed" or "Partial failure" => "Incomplete",
        _ => null
    };

    // Codes for the next step. The page words each one, because each names its own controls.
    internal static string[] Guidance(string operation, string invocation, string? scope, string? outcome,
        MetaTaggerRunSummary summary)
    {
        var limit = !summary.BudgetLimitReached ? null
            : operation.StartsWith("Cleanup", StringComparison.Ordinal) ? "RunLimitCleanup"
            : GenerationPolicy.NeedsBackfillAuthorization(operation, invocation, summary) ? "RunLimitBackfill"
            : scope is MetaTaggerRunSummaryFormatter.LibraryScope or "Entire library" ? "RunLimitContinue"
            : "RunLimitItem";
        var next = outcome switch
        {
            "Skipped: cooldown" => "CooldownSkipped",
            "Disabled" => "TaggingOff",
            "No item types selected" => "NoItemTypes",
            GenerationPolicy.BaselineUnavailableOutcome => "BaselineUnavailable",
            "Partial failure" => "PartialFailure",
            "Failed" => "Failed",
            "Interrupted" => "Interrupted",
            "Preview fallback" => "PreviewFallback",
            "Uncertain" => "Uncertain",
            _ => null
        };
        var earlierTags = summary.EarlierTagsUnverified ? "EarlierTagsUnverified" : null;
        return new[] { limit, next, earlierTags }.OfType<string>().ToArray();
    }

    // Item Apply recalculates current metadata, so only a state that Apply cannot change blocks it.
    internal static bool CanApply(string status)
        => status is not ("InvalidSettings" or "Protected" or "Unavailable" or "Disabled" or "OutOfScope" or "InstallationUnavailable");

    internal static MetaTaggerRunView View(MetaTaggerRunRecord record, bool includeItems = true, bool unchanged = false) => new()
    {
        RunId = record.RunId,
        PublicationRevision = record.PublicationRevision,
        Operation = record.Operation,
        OperationLabel = MetaTaggerRunSummaryFormatter.OperationLabel(record.Operation),
        Invocation = record.Invocation,
        ScopeLabel = MetaTaggerRunSummaryFormatter.ScopeLabel(record.Scope),
        ItemTypes = record.ItemTypes,
        LibraryPreview = IsLibraryPreview(record),
        ConfigurationRevision = record.ConfigurationRevision,
        StartedUtc = record.StartedUtc,
        EndedUtc = record.EndedUtc,
        Outcome = record.Outcome,
        OutcomeLabel = MetaTaggerRunSummaryFormatter.OutcomeLabel(record.Outcome),
        OutcomeTone = OutcomeTone(record.Outcome),
        Tone = Tone(record.Summary, record.Outcome),
        Incomplete = Incomplete(record.Outcome),
        Guidance = Guidance(record.Operation, record.Invocation, record.Scope, record.Outcome, record.Summary),
        FailureReason = record.FailureReason,
        DetailVersion = record.DetailVersion,
        RecordedRules = record.RecordedRules,
        DetailsAvailable = record.DetailsAvailable,
        DetailsTruncated = record.DetailsTruncated,
        DetailsUnavailableReason = record.DetailsUnavailableReason,
        Unchanged = unchanged,
        Summary = new MetaTaggerRunSummaryView(record.Summary),
        Items = includeItems ? record.Items.Select(ItemView).ToArray() : []
    };

    private static bool IsLibraryPreview(MetaTaggerRunRecord record)
        => record.Operation == "Preview" && record.Scope == MetaTaggerRunSummaryFormatter.LibraryScope
            && record.Summary.RunMode != nameof(Configuration.MetadataTagRunMode.RebuildTrackingLedger);

    // Run history can be unreadable or miss a run. The summary is saved before Next scheduled run clears, so it
    // still says to run Apply tags now first.
    internal static async Task<IReadOnlyList<MetaTaggerRunRecord>> RunsAsync(IMetaTaggerStateStore store,
        CancellationToken cancellationToken)
    {
        MetaTaggerRunSummary? summary = null;
        try { summary = await store.LoadSummaryAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (IsUnreadable(exception)) { }
        if (summary is not { EarlierTagsUnverified: true }) { return await store.LoadRunsAsync(cancellationToken).ConfigureAwait(false); }

        IReadOnlyList<MetaTaggerRunRecord> runs = [];
        try { runs = await store.LoadRunsAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (IsUnreadable(exception)) { }
        if (runs.Any(run => run.Summary.RunId == summary.RunId && run.Summary.EarlierTagsUnverified)) { return runs; }

        // The page ignores a run whose publication revision goes back, so a listed run keeps its own.
        var shown = runs.FirstOrDefault(run => run.RunId == summary.RunId) ?? new MetaTaggerRunRecord
        {
            RunId = summary.RunId, Operation = summary.PreviewOnly ? "Preview" : "Apply", Invocation = summary.Invocation,
            ConfigurationRevision = summary.ConfigurationRevision, StartedUtc = summary.LastRunUtc ?? DateTimeOffset.MinValue,
            DetailsAvailable = false
        };
        shown.Outcome = summary.Outcome;
        shown.Summary = summary;
        return runs.Where(run => run != shown).Append(shown).OrderByDescending(run => run.StartedUtc).ToArray();
    }

    private static bool IsUnreadable(Exception exception)
        => exception is IOException or System.Text.Json.JsonException or UnauthorizedAccessException;

    // The Review tab shows the newer of two Previews: the latest summary with its export, when it is a
    // generation Preview, and the latest library Preview retained in history. The same run counts as direct.
    internal static async Task<MetaTaggerReviewView> ReviewAsync(IMetaTaggerStateStore store, string? savedRevision,
        CancellationToken cancellationToken)
    {
        var summary = await store.LoadSummaryAsync(cancellationToken).ConfigureAwait(false);
        var latest = summary is null ? null : new MetaTaggerRunSummaryView(summary);
        var recorded = (await RunsAsync(store, cancellationToken).ConfigureAwait(false)).FirstOrDefault(IsLibraryPreview);
        var direct = summary is { PreviewOnly: true, RunMode: "" or "Incremental" or "FullScan" } ? summary : null;
        if (direct is not null && (recorded is null || recorded.RunId == direct.RunId || direct.LastRunUtc > recorded.StartedUtc))
        {
            var run = View(new MetaTaggerRunRecord
            {
                RunId = direct.RunId, Operation = "Preview", Invocation = direct.Invocation,
                Scope = MetaTaggerRunSummaryFormatter.LibraryScope, ConfigurationRevision = direct.ConfigurationRevision,
                StartedUtc = direct.LastRunUtc ?? DateTimeOffset.MinValue, Outcome = direct.Outcome, Summary = direct
            }, includeItems: false);
            var (status, changes) = await DirectChangesAsync(store, direct, savedRevision, cancellationToken).ConfigureAwait(false);
            return new() { Status = status, Source = "Direct", Tone = run.Summary.Tone, Summary = latest, Run = run, Changes = changes };
        }

        if (recorded is null) { return new() { Summary = latest }; }
        var tone = Tone(recorded.Summary, recorded.Summary.Outcome);
        if (recorded.ConfigurationRevision != savedRevision)
        {
            return new() { Status = "Stale", Source = "Recorded", Tone = tone, Summary = latest, Run = View(recorded, includeItems: false) };
        }
        var detail = await store.LoadRunAsync(recorded.RunId, cancellationToken).ConfigureAwait(false) ?? recorded;
        if (detail.DetailsTruncated && tone != "error") { tone = "warning"; }
        var view = View(detail, includeItems: false);
        if (!detail.DetailsAvailable)
        {
            return new() { Status = "DetailsUnavailable", Source = "Recorded", Tone = tone, Summary = latest, Run = view };
        }
        var retained = detail.Items.Where(item => item.AddedTags.Count > 0 || item.RemovedTags.Count > 0 || item.PreviewRemovedTags.Count > 0)
            .Select(item => new MetaTaggerPreviewChange
            {
                ItemId = item.ItemId, ItemName = item.Name, ItemType = item.ItemType,
                AddedTags = item.AddedTags, RemovedTags = item.RemovedTags, PreviewRemovedTags = item.PreviewRemovedTags
            }).ToArray();
        return new()
        {
            Status = retained.Length > 0 ? "Ready" : detail.DetailsTruncated || detail.Summary.ItemsChanged > 0 ? "Unavailable" : "NoChanges",
            Source = "Recorded", Tone = tone, Summary = latest, Run = view, Changes = retained
        };
    }

    private static async Task<(string Status, IReadOnlyCollection<MetaTaggerPreviewChange> Changes)> DirectChangesAsync(
        IMetaTaggerStateStore store, MetaTaggerRunSummary summary, string? savedRevision, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(summary.ConfigurationRevision)) { return ("Unavailable", []); }
        if (!string.Equals(summary.ConfigurationRevision, savedRevision, StringComparison.Ordinal)) { return ("Stale", []); }
        if (summary.PreviewChangesExported <= 0 || string.IsNullOrWhiteSpace(summary.PreviewChangesExportPath)) { return ("NoChanges", []); }
        var changes = await store.LoadPreviewChangesAsync(cancellationToken).ConfigureAwait(false);
        return changes.Count == summary.PreviewChangesExported
            && string.Equals(summary.PreviewChangesChecksum, MetaTaggerPreviewChangeChecksum.Compute(changes), StringComparison.Ordinal)
            ? ("Ready", changes) : ("Unavailable", []);
    }

    private static MetaTaggerRunItemView ItemView(MetaTaggerRunItem item) => new()
    {
        ItemId = item.ItemId,
        Name = item.Name,
        ItemType = item.ItemType,
        Outcome = item.Outcome,
        OutcomeLabel = MetaTaggerRunSummaryFormatter.OutcomeLabel(item.Outcome),
        OutcomeTone = OutcomeTone(item.Outcome),
        WriteLabel = MetaTaggerRunSummaryFormatter.WriteLabel(item.WriteOutcome, item.OwnershipOutcome),
        TagChanges = item.WriteOutcome == "Confirmed" || string.IsNullOrEmpty(item.WriteOutcome) && item.Outcome == "Applied" ? "Saved"
            : item.WriteOutcome == "Unconfirmed" ? "Attempted" : "Planned",
        Reason = item.Reason,
        KeptTags = item.KeptTags,
        AddedTags = item.AddedTags,
        RemovedTags = item.RemovedTags,
        PreviewRemovedTags = item.PreviewRemovedTags,
        SourceExplanations = item.SourceExplanations
    };
}
