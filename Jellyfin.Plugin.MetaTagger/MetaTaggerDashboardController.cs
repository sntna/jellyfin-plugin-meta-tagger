using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Plugin.MetaTagger.Configuration;

namespace Jellyfin.Plugin.MetaTagger;

[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("MetaTagger")]
public sealed class MetaTaggerDashboardController : ControllerBase
{
    private readonly IMetaTaggerStateStore _stateStore;
    private readonly Func<PluginConfiguration?> _getConfiguration;
    private readonly MetaTaggerRunner? _runner;
    private readonly Plugin? _plugin;

    public MetaTaggerDashboardController(IMetaTaggerStateStore stateStore, MetaTaggerRunner runner)
        : this(stateStore, () => Plugin.Instance?.Configuration, runner, Plugin.Instance)
    {
    }

    internal MetaTaggerDashboardController(
        IMetaTaggerStateStore stateStore,
        Func<PluginConfiguration?> getConfiguration,
        MetaTaggerRunner? runner = null,
        Plugin? plugin = null)
    {
        _stateStore = stateStore;
        _getConfiguration = getConfiguration;
        _runner = runner;
        _plugin = plugin;
    }

    [HttpPost("Settings")]
    [ProducesResponseType<MetaTaggerSettingsSaveResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<MetaTaggerSettingsSaveResult>(StatusCodes.Status400BadRequest)]
    public ActionResult<MetaTaggerSettingsSaveResult> SaveSettings([FromBody] MetaTaggerSettingsSaveRequest request)
    {
        var plugin = _plugin ?? throw new InvalidOperationException("Meta Tagger settings are unavailable.");
        var result = plugin.SaveSettings(request.Settings, request.NextRunActions);
        return result.Errors.Count > 0 ? BadRequest(result) : result;
    }

    [HttpGet("GenerationStatus")]
    public Task<MetaTaggerGenerationStatus> GetGenerationStatusAsync(CancellationToken cancellationToken)
        => Runner.GetGenerationStatusAsync(cancellationToken);

    [HttpPost("Installation/Confirm")]
    [ProducesResponseType<MetaTaggerGenerationStatus>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<MetaTaggerGenerationStatus> ConfirmInstallation()
    {
        try
        {
            return Runner.ConfirmInstallation();
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new ProblemDetails { Title = exception.Message, Status = StatusCodes.Status409Conflict });
        }
        catch (IOException exception)
        {
            return Conflict(new ProblemDetails { Title = exception.Message, Status = StatusCodes.Status409Conflict });
        }
    }

    [HttpGet("Runs")]
    public async Task<IReadOnlyList<MetaTaggerRunView>> GetRunsAsync(CancellationToken cancellationToken)
        => (await MetaTaggerRunRules.RunsAsync(_stateStore, cancellationToken).ConfigureAwait(false))
            .Select(run => MetaTaggerRunRules.View(run, includeItems: false)).ToArray();

    [HttpGet("Runs/{runId:guid}")]
    public async Task<ActionResult<MetaTaggerRunView>> GetRunAsync(Guid runId, [FromQuery] long? publicationRevision,
        CancellationToken cancellationToken)
    {
        if (publicationRevision is { } seen
            && await _stateStore.LoadUnchangedRunAsync(runId, seen, cancellationToken).ConfigureAwait(false) is { } unchanged)
        {
            return MetaTaggerRunRules.View(unchanged, includeItems: false, unchanged: true);
        }
        var record = await _stateStore.LoadRunAsync(runId, cancellationToken).ConfigureAwait(false);
        return record is null ? NotFound() : MetaTaggerRunRules.View(record);
    }

    [HttpGet("Libraries")]
    public IReadOnlyList<MetaTaggerLibrary> GetLibraries() => Runner.GetLibraries();

    [HttpGet("Items")]
    public ActionResult<MetaTaggerItemPage> BrowseItems(
        [FromQuery] string? searchTerm, [FromQuery] Guid? libraryId,
        [FromQuery] int startIndex = 0, [FromQuery] int limit = 25,
        [FromQuery] Guid? parentId = null, [FromQuery] bool hierarchical = false)
    {
        try { return Runner.BrowseItems(searchTerm, libraryId, startIndex, limit, parentId, hierarchical); }
        catch (ArgumentException exception) { return BadRequest(new ProblemDetails { Title = exception.Message }); }
    }

    [HttpPost("Example")]
    public Task<MetaTaggerItemInspection> GetExampleAsync(
        [FromBody] MetaTaggerExampleRequest request,
        CancellationToken cancellationToken)
    {
        return Runner.InspectItemAsync(request.ItemId, request.Configuration, cancellationToken);
    }

    [HttpGet("Items/{itemId:guid}")]
    public Task<MetaTaggerItemInspection> InspectItemAsync(Guid itemId, CancellationToken cancellationToken)
    {
        return Runner.InspectItemAsync(itemId, null, cancellationToken);
    }

    [HttpPost("Items/{itemId:guid}/Preview")]
    public Task<MetaTaggerItemInspection> PreviewItemAsync(Guid itemId, CancellationToken cancellationToken)
    {
        return Runner.PreviewItemAsync(itemId, cancellationToken);
    }

    [HttpPost("RunHandles/Preview")]
    public ActionResult<MetaTaggerRunStatus> StartPreview() => Start(RunRequest.DashboardPreview);

    [HttpPost("RunHandles/Apply")]
    public ActionResult<MetaTaggerRunStatus> StartApply() => Start(RunRequest.DashboardApply);

    [HttpPost("RunHandles/Items/{itemId:guid}/Apply")]
    public ActionResult<MetaTaggerRunStatus> StartItemApply(Guid itemId) => Start(RunRequest.ItemApply, itemId);

    private ActionResult<MetaTaggerRunStatus> Start(RunRequest request, Guid? itemId = null)
    {
        try { return Accepted(Runner.StartRun(request, itemId)); }
        catch (RunBusyException busy) { return Conflict(busy.Current); }
    }

    [HttpGet("RunHandles/Current")]
    public ActionResult<MetaTaggerRunStatus?> GetCurrentRun() => new JsonResult(Runner.GetCurrentRun());

    [HttpGet("RunHandles/{runId:guid}")]
    public ActionResult<MetaTaggerRunStatus> GetRunStatus(Guid runId)
    {
        var run = Runner.GetRunStatus(runId);
        return run is null ? NotFound() : run;
    }

    [HttpDelete("RunHandles/{runId:guid}")]
    public IActionResult CancelRun(Guid runId)
        => Runner.CancelRun(runId) ? Accepted() : NotFound();

    [HttpGet("Cleanup/Items")]
    [ProducesResponseType<IReadOnlyCollection<MetaTaggerCleanupItem>>(StatusCodes.Status200OK)]
    public IReadOnlyCollection<MetaTaggerCleanupItem> SearchCleanupItems([FromQuery] string searchTerm)
    {
        return Runner.SearchCleanupItems(searchTerm);
    }

    [HttpPost("Cleanup/Preview")]
    [ProducesResponseType<MetaTaggerCleanupPreviewView>(StatusCodes.Status200OK)]
    public async Task<MetaTaggerCleanupPreviewView> PreviewCleanupAsync(
        [FromBody] MetaTaggerCleanupRequest request,
        CancellationToken cancellationToken)
    {
        var preview = await Runner.PreviewCleanupAsync(request.ItemId, new Progress<double>(), cancellationToken).ConfigureAwait(false);
        return new MetaTaggerCleanupPreviewView
        {
            Token = preview.Token, MissingRecordedTags = preview.MissingRecordedTags, ItemId = preview.ItemId,
            Summary = new MetaTaggerRunSummaryView(preview.Summary), Changes = preview.Changes
        };
    }

    [HttpPost("Cleanup/Apply")]
    [ProducesResponseType<MetaTaggerRunSummaryView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MetaTaggerRunSummaryView>> ApplyCleanupAsync(
        [FromBody] MetaTaggerCleanupApplyRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return new MetaTaggerRunSummaryView(await Runner.ApplyCleanupAsync(request.Token, new Progress<double>(), cancellationToken)
                .ConfigureAwait(false));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new ProblemDetails { Title = exception.Message, Status = StatusCodes.Status409Conflict });
        }
    }

    private MetaTaggerRunner Runner => _runner
        ?? throw new InvalidOperationException("Meta Tagger runner is unavailable.");

    [HttpGet("Preview")]
    [ProducesResponseType<MetaTaggerReviewView>(StatusCodes.Status200OK)]
    public Task<MetaTaggerReviewView> GetLatestPreviewAsync(CancellationToken cancellationToken)
        => MetaTaggerRunRules.ReviewAsync(_stateStore, _getConfiguration()?.ConfigurationRevision, cancellationToken);
}
