namespace Jellyfin.Plugin.MetaTagger;

internal sealed record TagFormat(string GeneratedNamespace, string ManualNamespace, string Separator)
{
    internal string Skip { get; } = $"{ManualNamespace}tagger{Separator}skip";
    internal string Lock { get; } = $"{ManualNamespace}tagger{Separator}lock";
    internal string Force { get; } = $"{ManualNamespace}tagger{Separator}force";

    internal string GeneratedTag(string source, string normalizedValue)
        => $"{GeneratedNamespace}{source}{Separator}{normalizedValue}";

    internal bool IsGenerated(string tag) => IsPrefixed(tag, GeneratedNamespace);

    internal bool IsManual(string tag) => IsPrefixed(tag, ManualNamespace);

    internal string? TryGetGeneratedSource(string tag)
    {
        if (!IsGenerated(tag)) { return null; }
        var remainder = tag[GeneratedNamespace.Length..];
        var separatorIndex = remainder.IndexOf(Separator, StringComparison.Ordinal);
        return separatorIndex <= 0 ? null : remainder[..separatorIndex];
    }

    private static bool IsPrefixed(string tag, string prefix)
        => !string.IsNullOrWhiteSpace(tag) && tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
