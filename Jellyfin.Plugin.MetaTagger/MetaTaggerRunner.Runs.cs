using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerRunner
{
    // Protect only handle registration and snapshots. Execution holds _runGate separately.
    private readonly object _handlesLock = new();
    private readonly Dictionary<Guid, RunHandle> _handles = [];
    private readonly Queue<Guid> _runOrder = new();
    private RunHandle? _current;
    private const int RetainedRuns = 20;

    public MetaTaggerRunStatus StartItemApply(Guid itemId) => StartRun(RunRequest.ItemApply, itemId);

    internal MetaTaggerRunStatus StartRun(RunRequest request, Guid? itemId = null)
    {
        lock (_handlesLock)
        {
            if (_current is { Finished: false }) { throw new RunBusyException(_current.Snapshot()); }
            var run = Register(request, itemId, CancellationToken.None);
            _ = ExecuteDashboardRunAsync(run);
            return run.Snapshot();
        }
    }

    private RunHandle Register(RunRequest request, Guid? itemId, CancellationToken cancellationToken)
    {
        while (_handles.Count >= RetainedRuns) { _handles.Remove(_runOrder.Dequeue()); }
        var summary = itemId.HasValue ? CreateItemSummary() : new MetaTaggerRunSummary { Invocation = request.Invocation };
        var run = new RunHandle(request, itemId, summary, cancellationToken);
        _handles.Add(summary.RunId, run);
        _runOrder.Enqueue(summary.RunId);
        _current = run;
        return run;
    }

    public MetaTaggerRunStatus? GetCurrentRun()
    {
        lock (_handlesLock) { return _current?.Snapshot(); }
    }

    public MetaTaggerRunStatus? GetRunStatus(Guid runId)
    {
        lock (_handlesLock) { return _handles.GetValueOrDefault(runId)?.Snapshot(); }
    }

    public bool CancelRun(Guid runId)
    {
        lock (_handlesLock)
        {
            if (!_handles.TryGetValue(runId, out var run) || run.Finished) { return false; }
            _ = run.Cancellation.CancelAsync();
            return true;
        }
    }

    internal async Task<MetaTaggerRunSummary> RunLibraryAsync(
        RunRequest request, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (request.SingleItem || request.ClearGeneratedTags)
        {
            throw new ArgumentException("Use the item or tag removal entry point.", nameof(request));
        }

        // Jellyfin triggers still wait their turn. Only dashboard starts return a conflict.
        RunHandle run;
        while (true)
        {
            Task previous;
            lock (_handlesLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_current is not { Finished: false })
                {
                    run = Register(request, null, cancellationToken);
                    break;
                }
                previous = _current.Completion.Task;
            }
            await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try { return await ExecuteRunAsync(run, progress).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Preserve Jellyfin's token when it was the caller that stopped the run.
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task ExecuteDashboardRunAsync(RunHandle run)
    {
        await Task.Yield();
        try { await ExecuteRunAsync(run, new Progress<double>()).ConfigureAwait(false); }
        catch (OperationCanceledException) when (run.Summary.Outcome == "Cancelled") { }
        catch (Exception exception) { _logger.LogError(exception, "Dashboard run {RunId} failed", run.Summary.RunId); }
    }

    private async Task<MetaTaggerRunSummary> ExecuteRunAsync(RunHandle run, IProgress<double> progress)
    {
        var token = run.Cancellation.Token;
        void Started() { lock (_handlesLock) { run.Started = true; } }
        try
        {
            if (run.ItemId is { } id)
            {
                return await ApplyItemCoreAsync(id, run.Summary, token, Started).ConfigureAwait(false);
            }
            await _runGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Started();
                _pendingCleanup = null;
                return await RunCoordinatedAsync(progress, token, run.Request, summary: run.Summary).ConfigureAwait(false);
            }
            finally { _runGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var record = !run.Started && run.ItemId is { } itemId
                ? CreateRunRecord(run.Summary, "Apply", itemId.ToString("N")) : null;
            if (run.Summary.Outcome != "Uncertain") { run.Summary.Outcome = "Cancelled"; }
            if (record is not null) { await PublishHistoryAsync(record, finished: true).ConfigureAwait(false); }
            throw;
        }
        catch (Exception exception)
        {
            if (run.Summary.Outcome != "Uncertain") { run.Summary.Outcome = "Failed"; }
            run.Error = exception is InvalidOperationException ? exception.Message
                : "The run failed. Check its history and the Jellyfin server log before retrying.";
            throw;
        }
        finally
        {
            lock (_handlesLock)
            {
                run.Completion.SetResult();
                run.Cancellation.Dispose();
            }
        }
    }

    private MetaTaggerRunSummary CreateItemSummary() => new()
    {
        LastRunUtc = _clock.UtcNow, RunMode = "ItemGeneration", PreviewOnly = false, ItemsRemaining = 1
    };

    private sealed class RunHandle(RunRequest request, Guid? itemId, MetaTaggerRunSummary summary, CancellationToken token)
    {
        internal RunRequest Request { get; } = request;
        internal Guid? ItemId { get; } = itemId;
        internal MetaTaggerRunSummary Summary { get; } = summary;
        internal CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Finished => Completion.Task.IsCompleted;
        internal bool Started { get; set; }
        internal string? Error { get; set; }

        internal MetaTaggerRunStatus Snapshot()
        {
            var finished = Finished ? Summary.CopyForHistory() : null;
            var scope = ItemId?.ToString("N") ?? MetaTaggerRunSummaryFormatter.LibraryScope;
            return new()
            {
                RunId = Summary.RunId, ItemId = ItemId, Invocation = Request.Invocation,
                State = Finished ? Summary.Outcome : Cancellation.IsCancellationRequested ? "Cancelling" : Started ? "Running" : "Queued",
                PreviewOnly = Summary.PreviewOnly, ItemsScanned = Summary.ItemsScanned, WritesApplied = Summary.WritesApplied,
                ScopeLabel = finished is null ? null : MetaTaggerRunSummaryFormatter.ScopeLabel(scope),
                Guidance = finished is null ? null : MetaTaggerRunRules.Guidance(finished.PreviewOnly ? "Preview" : "Apply",
                    Request.Invocation, scope, finished.Outcome, finished),
                Summary = finished is null ? null : new MetaTaggerRunSummaryView(finished), Error = Finished ? Error : null
            };
        }
    }
}

internal sealed class RunBusyException(MetaTaggerRunStatus current) : InvalidOperationException
{
    internal MetaTaggerRunStatus Current { get; } = current;
}

public sealed class MetaTaggerRunStatus
{
    public Guid RunId { get; init; }
    public Guid? ItemId { get; init; }
    public string Invocation { get; init; } = string.Empty;
    public string State { get; init; } = "Queued";
    public bool PreviewOnly { get; init; }
    public int ItemsScanned { get; init; }
    public int WritesApplied { get; init; }
    public string? ScopeLabel { get; init; }
    public string[]? Guidance { get; init; }
    public MetaTaggerRunSummaryView? Summary { get; init; }
    public string? Error { get; init; }
}
