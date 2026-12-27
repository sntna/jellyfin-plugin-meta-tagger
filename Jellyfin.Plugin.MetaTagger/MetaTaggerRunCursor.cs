namespace Jellyfin.Plugin.MetaTagger;

public sealed class MetaTaggerRunCursor
{
    public string[] PendingItemIds { get; set; } = [];

    public int NextIndex { get; set; }

    // Unrecorded tags on items this cycle passed while they waited for backfill authorization, by item ID.
    // Null when version 0.2.0 saved the cursor.
    public Dictionary<string, string[]>? WaitingTags { get; set; }
}
