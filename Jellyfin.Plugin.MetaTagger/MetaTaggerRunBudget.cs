using Jellyfin.Plugin.MetaTagger.Configuration;

namespace Jellyfin.Plugin.MetaTagger;

public sealed class MetaTaggerRunBudget
{
    private readonly int _maxItems;
    private readonly int _maxWrites;
    private readonly int _maxMinutes;
    private readonly DateTimeOffset _startedUtc;

    public MetaTaggerRunBudget(PluginConfiguration configuration, DateTimeOffset startedUtc)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _maxItems = configuration.MaxItemsPerRun;
        _maxWrites = configuration.MaxWritesPerRun;
        _maxMinutes = configuration.MaxRunMinutes;
        _startedUtc = startedUtc;
        WriteDelay = TimeSpan.FromMilliseconds(Math.Max(0, configuration.WriteDelayMilliseconds));
    }

    public TimeSpan WriteDelay { get; }

    public bool ShouldStopBeforeItem(MetaTaggerRunSummary summary, DateTimeOffset nowUtc, out string reason)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (_maxItems > 0 && summary.ItemsScanned >= _maxItems)
        {
            reason = "max-items";
            return true;
        }

        if (_maxMinutes > 0 && nowUtc - _startedUtc >= TimeSpan.FromMinutes(_maxMinutes))
        {
            reason = "max-run-minutes";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    internal static void MarkBudgetLimitReached(MetaTaggerRunSummary summary, string reason, int itemsRemaining)
    {
        summary.BudgetLimitReached = true;
        summary.BudgetLimitReason = reason;
        summary.ItemsRemaining = Math.Max(0, itemsRemaining);
    }

    public bool CanWrite(MetaTaggerRunSummary summary, out string reason)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (_maxWrites > 0 && summary.WritesApplied >= _maxWrites)
        {
            reason = "max-writes";
            return false;
        }

        reason = string.Empty;
        return true;
    }
}
