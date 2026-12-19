namespace Jellyfin.Plugin.MetaTagger.Configuration;

public static class PluginConfigurationValidator
{
    private const int MaxPrefixLength = 32;
    private const int MaxSeparatorLength = 8;
    private const string DefaultGeneratedPrefix = "meta";
    private const string DefaultManualPrefix = "manual";
    private const string DefaultSeparator = ":";

    public static PluginConfigurationValidationResult Validate(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var errors = new List<PluginConfigurationFieldError>();
        var separator = NormalizeSeparator(configuration.TagSeparator, errors);
        var generatedPrefix = NormalizePrefix(
            configuration.GeneratedTagPrefix,
            nameof(PluginConfiguration.GeneratedTagPrefix),
            "Generated tag prefix",
            DefaultGeneratedPrefix,
            separator,
            errors);
        var manualPrefix = NormalizePrefix(
            configuration.ManualTagPrefix,
            nameof(PluginConfiguration.ManualTagPrefix),
            "Manual tag prefix",
            DefaultManualPrefix,
            separator,
            errors);

        var generatedNamespace = generatedPrefix + separator;
        var manualNamespace = manualPrefix + separator;
        if (string.Equals(generatedNamespace, manualNamespace, StringComparison.OrdinalIgnoreCase))
        {
            const string Conflict = "The generated and manual prefixes must be different.";
            errors.Add(new(nameof(PluginConfiguration.GeneratedTagPrefix), Conflict));
            errors.Add(new(nameof(PluginConfiguration.ManualTagPrefix), Conflict));
            generatedNamespace = DefaultGeneratedPrefix + separator;
            manualNamespace = DefaultManualPrefix + separator;
        }

        return new PluginConfigurationValidationResult(errors, generatedNamespace, manualNamespace, separator);
    }

    public static PluginConfiguration Sanitize(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return Sanitize(configuration, Validate(configuration));
    }

    internal static PluginConfiguration Sanitize(PluginConfiguration configuration, PluginConfigurationValidationResult validation)
    {
        var generatedPrefix = RemoveTrailingSeparator(validation.EffectiveGeneratedNamespace, validation.EffectiveSeparator);
        var manualPrefix = RemoveTrailingSeparator(validation.EffectiveManualNamespace, validation.EffectiveSeparator);

        return new PluginConfiguration
        {
            Installation = configuration.Installation?.Copy(),
            ConfigurationRevision = configuration.ConfigurationRevision,
            IsEnabled = configuration.IsEnabled,
            GeneratedTagPrefix = generatedPrefix,
            TagSeparator = validation.EffectiveSeparator,
            ManualTagPrefix = manualPrefix,
            EnableGenres = configuration.EnableGenres,
            EnableParentalRating = configuration.EnableParentalRating,
            EnableExistingTagsAsKeywords = configuration.EnableExistingTagsAsKeywords,
            MaxKeywordTagsPerItem = ClampToZero(configuration.MaxKeywordTagsPerItem),
            ExcludedKeywordPrefixes = configuration.ExcludedKeywordPrefixes ?? string.Empty,
            EnableStudios = configuration.EnableStudios,
            EnableProductionCountries = configuration.EnableProductionCountries,
            EnableProviderIds = configuration.EnableProviderIds,
            EnableProductionYear = configuration.EnableProductionYear,
            EnableAudioLanguages = configuration.EnableAudioLanguages,
            EnableSubtitleLanguages = configuration.EnableSubtitleLanguages,
            IncludeParentSeriesMetadataOnEpisodes = configuration.IncludeParentSeriesMetadataOnEpisodes,
            IncludeMovies = configuration.IncludeMovies,
            IncludeSeries = configuration.IncludeSeries,
            IncludeEpisodes = configuration.IncludeEpisodes,
            IncludeVideos = configuration.IncludeVideos,
            RunAfterLibraryScan = configuration.RunAfterLibraryScan,
            MinimumMinutesBetweenAutoRuns = ClampToZero(configuration.MinimumMinutesBetweenAutoRuns),
            MaxItemsPerRun = ClampToZero(configuration.MaxItemsPerRun),
            MaxWritesPerRun = ClampToZero(configuration.MaxWritesPerRun),
            MaxRunMinutes = ClampToZero(configuration.MaxRunMinutes),
            WriteDelayMilliseconds = ClampToZero(configuration.WriteDelayMilliseconds),
            PreviewOnly = configuration.PreviewOnly,
            QuietLogging = configuration.QuietLogging,
            LastRunSummaryText = configuration.LastRunSummaryText ?? "No runs recorded.",
            DefaultRunMode = configuration.DefaultRunMode,
            ForceFullScanOnNextRun = configuration.ForceFullScanOnNextRun,
            RebuildTrackingLedgerOnNextRun = configuration.RebuildTrackingLedgerOnNextRun,
            ClaimExistingGeneratedTagsForCleanup = configuration.ClaimExistingGeneratedTagsForCleanup,
            ClaimExistingGeneratedTagsOnNextRun = configuration.ClaimExistingGeneratedTagsOnNextRun,
            StaleTagMode = configuration.StaleTagMode
        };
    }

    public static IReadOnlyCollection<string> GetExcludedKeywordPrefixes(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return (configuration.ExcludedKeywordPrefixes ?? string.Empty)
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(prefix => prefix.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string NormalizeSeparator(string? value, ICollection<PluginConfigurationFieldError> errors)
    {
        const string Field = nameof(PluginConfiguration.TagSeparator);
        var separator = value?.Trim() ?? string.Empty;
        if (separator.Length == 0)
        {
            errors.Add(new(Field, "Tag separator must not be empty."));
            return DefaultSeparator;
        }

        if (separator.Length > MaxSeparatorLength || separator.Any(IsUnsafeNamespaceCharacter))
        {
            errors.Add(new(Field, $"Tag separator must be {MaxSeparatorLength} characters or fewer and cannot contain spaces or invisible characters."));
            return DefaultSeparator;
        }

        return separator;
    }

    private static string NormalizePrefix(
        string? value,
        string field,
        string fieldName,
        string defaultPrefix,
        string separator,
        ICollection<PluginConfigurationFieldError> errors)
    {
        var prefix = value?.Trim() ?? string.Empty;
        while (prefix.EndsWith(separator, StringComparison.Ordinal))
        {
            prefix = prefix[..^separator.Length];
        }

        if (prefix.Length == 0)
        {
            errors.Add(new(field, $"{fieldName} must not be empty."));
            return defaultPrefix;
        }

        if (prefix.Length > MaxPrefixLength || prefix.Any(IsUnsafeNamespaceCharacter))
        {
            errors.Add(new(field, $"{fieldName} must be {MaxPrefixLength} characters or fewer and cannot contain spaces or invisible characters."));
            return defaultPrefix;
        }

        return prefix;
    }

    private static string RemoveTrailingSeparator(string namespaceValue, string separator)
    {
        return namespaceValue.EndsWith(separator, StringComparison.Ordinal)
            ? namespaceValue[..^separator.Length]
            : namespaceValue;
    }

    private static bool IsUnsafeNamespaceCharacter(char character)
    {
        return char.IsWhiteSpace(character) || char.IsControl(character);
    }

    private static int ClampToZero(int value)
    {
        return Math.Max(0, value);
    }
}
