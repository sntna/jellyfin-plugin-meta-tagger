using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.MetaTagger;

public abstract class MetaTaggerScheduledTaskBase : IScheduledTask
{
    private readonly MetaTaggerRunner _runner;

    protected MetaTaggerScheduledTaskBase(MetaTaggerRunner runner)
    {
        _runner = runner;
    }

    public abstract string Name { get; }

    public abstract string Key { get; }

    public abstract string Description { get; }

    public string Category => "Meta Tagger";

    private protected abstract RunRequest Request { get; }

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _runner.RunLibraryAsync(Request, progress, cancellationToken);

    public virtual IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return [];
    }
}
