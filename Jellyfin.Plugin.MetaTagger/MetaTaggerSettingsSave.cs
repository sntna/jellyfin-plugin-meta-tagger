using Jellyfin.Plugin.MetaTagger.Configuration;

namespace Jellyfin.Plugin.MetaTagger;

public sealed class MetaTaggerSettingsSaveRequest
{
    // The draft of every setting. Its next-run action values are ignored; NextRunActions carries those.
    public PluginConfiguration Settings { get; set; } = new();

    public MetaTaggerNextRunActionRequests NextRunActions { get; set; } = new();
}

// A null action is not requested, so the save keeps whatever a run left there.
public sealed class MetaTaggerNextRunActionRequests
{
    public bool? ForceFullScanOnNextRun { get; set; }

    public bool? RebuildTrackingLedgerOnNextRun { get; set; }

    public bool? ClaimExistingGeneratedTagsOnNextRun { get; set; }
}

public sealed class MetaTaggerSettingsSaveResult
{
    public string? ConfigurationRevision { get; init; }

    public PluginConfiguration? Settings { get; init; }

    public IReadOnlyList<PluginConfigurationFieldError> Errors { get; init; } = [];
}
