using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.MetaTagger.Configuration;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerRunner
{
    internal async Task RecordPostScanCooldownSkipAsync(CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var configuration = _host.GetConfiguration();
            var summary = new MetaTaggerRunSummary
            {
                LastRunUtc = _clock.UtcNow, Invocation = "PostScan", PreviewOnly = configuration.PreviewOnly,
                ConfigurationRevision = configuration.ConfigurationRevision
            };
            var record = CreateRunRecord(summary, "Automatic run", "Configured item types across all libraries", "PostScan", configuration: configuration);
            summary.Outcome = "Skipped: cooldown";
            // A skipped trigger is history, not a tagging run. Keep the last-run timestamp
            // and preview export intact so repeated scans cannot extend the cooldown.
            await PublishHistoryAsync(record, finished: true).ConfigureAwait(false);
        }
        finally { _runGate.Release(); }
    }

    private MetaTaggerRunRecord CreateRunRecord(MetaTaggerRunSummary summary, string operation, string scope,
        string invocation = "Dashboard", string[]? itemTypes = null, PluginConfiguration? configuration = null,
        TagRules? rules = null)
    {
        summary.Outcome = "Running";
        summary.Invocation = invocation;
        configuration ??= CloneConfiguration(_host.GetConfiguration());
        return new MetaTaggerRunRecord
        {
            RunId = summary.RunId, Operation = operation, Scope = scope, Invocation = invocation,
            ConfigurationRevision = summary.ConfigurationRevision, StartedUtc = summary.LastRunUtc ?? _clock.UtcNow,
            Summary = summary, DetailVersion = 1, RecordedRules = MetaTaggerRecordedRules.Capture(configuration, rules),
            ItemTypes = itemTypes ?? GetIncludedItemTypes(configuration).Select(type => type.ToString()).ToArray()
        };
    }

    private async Task PublishHistoryAsync(MetaTaggerRunRecord record, bool finished = false)
    {
        if (finished)
        {
            CompleteOutcome(record.Summary);
            record.Outcome = record.Summary.Outcome;
            record.EndedUtc = _clock.UtcNow;
        }

        record.PublicationRevision++;
        try
        {
            await _stateStore.SaveRunAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // History is display data; the ownership checkpoint remains authoritative.
            _logger.LogError(exception, "Meta Tagger run history could not be published for {RunId}. Do not repeat writes based on missing history.", record.RunId);
        }
    }

    // Each publication rewrites and flushes the run's detail file and the history index.
    // Library progress publishes on this interval; the start and finish always publish.
    private static readonly TimeSpan HistoryProgressInterval = TimeSpan.FromSeconds(2);

    private async Task<DateTimeOffset> PublishHistoryProgressAsync(MetaTaggerRunRecord record, DateTimeOffset lastPublished,
        bool force = false)
    {
        var now = _clock.UtcNow;
        if (!force && now - lastPublished < HistoryProgressInterval) { return lastPublished; }
        await PublishHistoryAsync(record).ConfigureAwait(false);
        return now;
    }

    private static void CompleteOutcome(MetaTaggerRunSummary summary)
    {
        if (summary.Outcome == "Running")
        {
            summary.Outcome = summary.BudgetLimitReached ? "Budget limited" : summary.Failures > 0 ? "Partial failure" : "Completed";
        }
    }
}
