namespace Jellyfin.Plugin.MetaTagger;

public sealed class MetaTaggerRunCursor
{
    public string[] PendingItemIds { get; set; } = [];

    public int NextIndex { get; set; }

    // This cycle passed an item whose unrecorded tags wait for backfill authorization.
    public bool ClaimWaits { get; set; }
}
