using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.MetaTagger;

public sealed class LibraryPostScanTask : ILibraryPostScanTask
{
    private readonly MetaTaggerRunner _runner;
    private readonly IMetaTaggerStateStore _stateStore;
    private readonly IMetaTaggerClock _clock;

    public LibraryPostScanTask(
        MetaTaggerRunner runner,
        IMetaTaggerStateStore stateStore,
        IMetaTaggerClock clock)
    {
        _runner = runner;
        _stateStore = stateStore;
        _clock = clock;
    }

    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var settings = _runner.GetPostScanSettings();
        if (!settings.RunAfterLibraryScan)
        {
            return;
        }

        if (settings.MinimumMinutesBetweenAutoRuns > 0)
        {
            var summary = await _stateStore.LoadSummaryAsync(cancellationToken).ConfigureAwait(false);
            if (summary?.LastRunUtc is { } lastRun
                && _clock.UtcNow - lastRun < TimeSpan.FromMinutes(settings.MinimumMinutesBetweenAutoRuns))
            {
                await _runner.RecordPostScanCooldownSkipAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        try
        {
            await _runner.RunLibraryAsync(RunRequest.PostScan, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The dashboard stopped this run. Jellyfin rethrows cancellation from a post-scan task,
            // which would skip its later post-scan tasks and mark the whole library scan cancelled.
        }
    }
}
