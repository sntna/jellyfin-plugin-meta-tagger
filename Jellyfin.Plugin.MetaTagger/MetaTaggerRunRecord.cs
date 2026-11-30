using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MetaTagger;

public sealed class MetaTaggerRunRecord
{
    private const int DetailItemLimit = 1000;
    internal const int DetailByteLimit = 5 * 1024 * 1024;

    public Guid RunId { get; init; } = Guid.NewGuid();
    public string Operation { get; init; } = "Preview";
    public string Invocation { get; init; } = "Dashboard";
    public string Scope { get; init; } = "Configured item types across all libraries";
    public string[] ItemTypes { get; set; } = [];
    public int DetailVersion { get; init; }
    public Dictionary<string, string>? RecordedRules { get; set; }
    public string? DetailsUnavailableReason { get; set; }
    public long PublicationRevision { get; set; }
    public string? ConfigurationRevision { get; set; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedUtc { get; set; }
    public string Outcome { get; set; } = "Running";
    public string? FailureReason { get; set; }
    public MetaTaggerRunSummary Summary { get; set; } = new();
    public bool DetailsAvailable { get; set; } = true;
    public bool DetailsTruncated { get; set; }
    public List<MetaTaggerRunItem> Items { get; set; } = [];
    [JsonIgnore]
    private int DetailBytes { get; set; }

    public void AddItem(MetaTaggerRunItem item)
    {
        if (!CanRetainItem()) { return; }

        if (Items.Count == 0 && DetailBytes == 0)
        {
            DetailBytes = JsonSerializer.SerializeToUtf8Bytes(RecordedRules).Length + 2;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
        if (bytes > DetailByteLimit - DetailBytes)
        {
            DetailsTruncated = true;
            return;
        }

        DetailBytes += bytes;
        Items.Add(item);
    }

    // Call only when there is a candidate row, so filling the last slot is not truncation.
    internal bool CanRetainItem()
    {
        if (Items.Count < DetailItemLimit) { return true; }
        DetailsTruncated = true;
        return false;
    }

    internal MetaTaggerRunRecord CopyWithoutItems()
    {
        var copy = (MetaTaggerRunRecord)MemberwiseClone();
        copy.Items = [];
        copy.DetailBytes = 0;
        return copy;
    }
}

public sealed class MetaTaggerRunItem
{
    public string ItemId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ItemType { get; init; } = string.Empty;
    public string Outcome { get; init; } = "Not checked";
    public string WriteOutcome { get; init; } = "Unavailable";
    public string OwnershipOutcome { get; init; } = "Unavailable";
    public IReadOnlyCollection<string> KeptTags { get; init; } = [];
    public string? Reason { get; init; }
    public string? GenerationEligibility { get; init; }
    public IReadOnlyCollection<MetaTaggerSourceExplanation> SourceExplanations { get; init; } = [];
    public IReadOnlyCollection<string> AddedTags { get; init; } = [];
    public IReadOnlyCollection<string> RemovedTags { get; init; } = [];
    public IReadOnlyCollection<string> PreviewRemovedTags { get; init; } = [];
}
