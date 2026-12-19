using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.MetaTagger;

// The one place that turns stored run values into the words the log and the dashboard show.
public static partial class MetaTaggerRunSummaryFormatter
{
    internal const string LibraryScope = "Configured item types across all libraries";

    public static string Format(MetaTaggerRunSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        var timestamp = summary.LastRunUtc?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
            ?? "unknown time";
        var preview = summary.PreviewOnly ? "preview" : "apply";
        var runMode = summary.RunMode switch
        {
            "Incremental" => "New or changed items",
            "FullScan" => "All selected item types",
            "RebuildTrackingLedger" => "Rebuild plugin tag records",
            "ClearGeneratedTags" => "Remove plugin tags",
            "ItemGeneration" => "One item",
            _ => summary.RunMode
        };
        var budget = summary.BudgetLimitReached ? $", run limit reached: {RunLimitLabel(summary.BudgetLimitReason)}" : string.Empty;
        var export = string.IsNullOrWhiteSpace(summary.PreviewChangesExportPath)
            ? string.Empty
            : $", export {Path.GetFileName(summary.PreviewChangesExportPath)}";
        var authorization = summary.BackfillAuthorization switch
        {
            "Item types" => string.Join(", ", summary.AuthorizedItemTypes),
            "Single item" => $"item {summary.AuthorizedItemId}",
            _ => "none"
        };
        var generation = summary.RunMode == "ClearGeneratedTags" ? string.Empty : string.Format(
            CultureInfo.InvariantCulture,
            ", items processed {0}, existing baseline excluded {1}, eligibility unavailable {2}, baseline {3}, backfill authorization granted {4}, existing baseline previewed {5}",
            summary.ItemsProcessed, summary.ItemsSkippedBaseline, summary.ItemsSkippedEligibilityUnavailable,
            summary.BaselineStatus, authorization, summary.ItemsPreviewedBaseline);

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}: {1} ({2}), items checked {3}, items skipped: Jellyfin locks {4}, items with tag differences {5}, tags to add {6}, tags to remove {7}, estimated item updates {8}, items updated {9}, failures {10}{11}{12}{13}.",
            timestamp,
            runMode,
            preview,
            summary.ItemsScanned,
            summary.ItemsSkippedLocked,
            summary.ItemsChanged,
            summary.TagsAdded,
            summary.TagsRemoved,
            summary.EstimatedWrites,
            summary.WritesApplied,
            summary.Failures,
            budget,
            export,
            generation);
    }

    // Stored outcomes stay compatible; these are the glossary words for them.
    internal static string OutcomeLabel(string? outcome) => outcome switch
    {
        null or "" => "Outcome unavailable",
        "Cancelled" => "Stopped",
        "Changes" => "Tag differences",
        "Applied" => "Updated",
        "Up to date" => "No tag differences",
        "Protected" => "Skipped: protected",
        "Disabled" => "Tagging is off",
        "Uncertain" => "Update not confirmed",
        "Budget limited" => "Run limit reached",
        "InvalidSettings" => "Invalid settings",
        "OutOfScope" => "Item type not selected",
        "Partial failure" => "Some items failed",
        "Legacy summary" => "Imported run summary",
        "Preview fallback" => "No tags changed; plugin tag records unavailable",
        _ => outcome
    };

    internal static string? OperationLabel(string? operation) => operation switch
    {
        "Cleanup apply" => "Remove plugin tags",
        "Cleanup preview" => "Preview tag removal",
        "Preview" => "Preview tag changes",
        "Apply" => "Apply tag changes",
        _ => operation
    };

    internal static string ScopeLabel(string? scope) => scope switch
    {
        null or "" => "Item selection unavailable",
        "Entire library" => "All libraries",
        LibraryScope => "Selected item types across all libraries",
        _ when ItemScope().IsMatch(scope) => "One item",
        _ => scope
    };

    internal static string? RunLimitLabel(string? reason) => reason switch
    {
        "max-items" => "maximum items checked",
        "max-writes" => "maximum items updated",
        "max-run-minutes" => "maximum run time",
        _ => reason
    };

    internal static string WriteLabel(string? writeOutcome, string? ownershipOutcome)
    {
        var write = writeOutcome switch
        {
            "Proposal" => "Preview proposal. No tags changed.",
            "NotAttempted" => "No tag update attempted.",
            "Confirmed" => "Tag update confirmed.",
            "Unconfirmed" => "Tag update attempted; completion unconfirmed. Inspect the item before retrying.",
            _ => "Write confirmation detail is unavailable for this older item result."
        };
        return write + ownershipOutcome switch
        {
            "Confirmed" => " Plugin tag records confirmed.",
            "Unconfirmed" => " Plugin tag records could not be confirmed.",
            _ => string.Empty
        };
    }

    [GeneratedRegex("^[a-f0-9-]{32,36}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemScope();
}
