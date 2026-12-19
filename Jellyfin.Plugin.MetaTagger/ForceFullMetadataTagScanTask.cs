namespace Jellyfin.Plugin.MetaTagger;

public sealed class ForceFullMetadataTagScanTask : MetaTaggerScheduledTaskBase
{
    public ForceFullMetadataTagScanTask(MetaTaggerRunner runner)
        : base(runner)
    {
    }

    public override string Name => "Check all items for metadata tag changes";

    public override string Key => Request.Invocation;

    public override string Description => "Rechecks all selected item types, including unchanged items. Previews changes when Preview scheduled and post-scan runs is checked; otherwise applies them. Respects locks, skip tags, and run limits.";

    private protected override RunRequest Request => RunRequest.CheckAll;
}
