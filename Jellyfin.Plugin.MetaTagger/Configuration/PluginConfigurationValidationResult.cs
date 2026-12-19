namespace Jellyfin.Plugin.MetaTagger.Configuration;

public sealed class PluginConfigurationValidationResult
{
    public PluginConfigurationValidationResult(
        IReadOnlyList<PluginConfigurationFieldError> fieldErrors,
        string effectiveGeneratedNamespace,
        string effectiveManualNamespace,
        string effectiveSeparator)
    {
        FieldErrors = fieldErrors;
        Errors = fieldErrors.Select(error => error.Message).Distinct(StringComparer.Ordinal).ToArray();
        EffectiveGeneratedNamespace = effectiveGeneratedNamespace;
        EffectiveManualNamespace = effectiveManualNamespace;
        EffectiveSeparator = effectiveSeparator;
    }

    internal TagFormat Format => new(EffectiveGeneratedNamespace, EffectiveManualNamespace, EffectiveSeparator);

    public bool IsValid => Errors.Count == 0;

    public IReadOnlyCollection<string> Errors { get; }

    // One entry per invalid field. A problem that spans two fields, such as equal prefixes, names both.
    public IReadOnlyList<PluginConfigurationFieldError> FieldErrors { get; }

    public string EffectiveGeneratedNamespace { get; }

    public string EffectiveManualNamespace { get; }

    public string EffectiveSeparator { get; }
}
