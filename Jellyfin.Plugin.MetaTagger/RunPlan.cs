using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTagger.Configuration;

namespace Jellyfin.Plugin.MetaTagger;

internal enum LedgerAccess { Available, Unreadable, WriteFailed }

internal sealed record RunRequest
{
    private RunRequest(string invocation) => Invocation = invocation;

    internal string Invocation { get; private init; }
    internal bool GrantsBackfill { get; private init; }
    private GenerationSource Source { get; init; }
    private bool? PreviewOnly { get; init; }
    private MetadataTagRunMode? Mode { get; init; }
    private bool Force { get; init; }
    private bool UseNextActions { get; init; }
    internal bool SingleItem { get; private init; }
    internal bool ClearGeneratedTags { get; private init; }
    internal Guid? CleanupItemId { get; private init; }
    internal FrozenDictionary<string, FrozenSet<string>>? ApprovedCleanupChanges { get; private init; }

    internal static RunRequest Daily { get; } = new("DefaultScheduled") { UseNextActions = true };
    internal static RunRequest PostScan { get; } = new("PostScan") { Source = GenerationSource.PostScan };
    internal static RunRequest Apply { get; } = new("MetaTaggerApplyTags")
    {
        PreviewOnly = false, GrantsBackfill = true, Source = GenerationSource.ApplyTask
    };
    internal static RunRequest Preview { get; } = new("MetaTaggerPreviewTags") { PreviewOnly = true };
    internal static RunRequest DashboardPreview { get; } = Preview with { Invocation = "Dashboard" };
    internal static RunRequest DashboardApply { get; } = Apply with { Invocation = "Dashboard", GrantsBackfill = true };
    internal static RunRequest CheckAll { get; } = new("MetaTaggerForceFullScan") { Mode = MetadataTagRunMode.FullScan, Force = true };
    internal static RunRequest Rebuild { get; } = new("MetaTaggerRebuildLedger")
    {
        PreviewOnly = true, Mode = MetadataTagRunMode.RebuildTrackingLedger
    };
    internal static RunRequest ItemApply { get; } = new("Dashboard")
    {
        SingleItem = true, Force = true, PreviewOnly = false, GrantsBackfill = true, Mode = MetadataTagRunMode.Incremental
    };
    internal static RunRequest ItemPreview { get; } = new("Dashboard")
    {
        SingleItem = true, Force = true, PreviewOnly = true, Mode = MetadataTagRunMode.Incremental
    };

    internal static RunRequest Removal(Guid? itemId, IEnumerable<MetaTaggerPreviewChange>? approved = null)
        => new("ExplicitOptions")
        {
            ClearGeneratedTags = true, CleanupItemId = itemId, Mode = MetadataTagRunMode.Incremental,
            PreviewOnly = approved is null,
            ApprovedCleanupChanges = approved?.ToFrozenDictionary(change => change.ItemId,
                change => change.RemovedTags.ToFrozenSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
        };

    // History and the ledger write probe need the requested settings before ledger access is known.
    internal BoundRun Bind(PluginConfiguration saved)
    {
        var validation = PluginConfigurationValidator.Validate(saved);
        var configuration = PluginConfigurationValidator.Sanitize(saved, validation);
        var rebuild = UseNextActions && configuration.RebuildTrackingLedgerOnNextRun;
        var force = UseNextActions && configuration.ForceFullScanOnNextRun;
        var claim = (UseNextActions || Source == GenerationSource.PostScan) && configuration.ClaimExistingGeneratedTagsOnNextRun;
        var actions = rebuild ? MetaTaggerOneTimeAction.Rebuild
            : force ? MetaTaggerOneTimeAction.Force : MetaTaggerOneTimeAction.None;
        if (UseNextActions && claim) { actions |= MetaTaggerOneTimeAction.Claim; }
        var uncertain = !ClearGeneratedTags && configuration.Installation?.Origin == InstallationOrigin.Uncertain;
        var mode = rebuild ? MetadataTagRunMode.RebuildTrackingLedger
            : force ? MetadataTagRunMode.FullScan : Mode ?? configuration.DefaultRunMode;
        var rules = new TagRules(validation.Format,
            ClearGeneratedTags ? StaleTagMode.Remove : configuration.StaleTagMode,
            !SingleItem && !ClearGeneratedTags && (configuration.ClaimExistingGeneratedTagsForCleanup || claim));
        return new(this, configuration, validation, Source, mode, Force || force,
            uncertain || (PreviewOnly ?? configuration.PreviewOnly), uncertain, rules, actions);
    }
}

internal sealed record BoundRun(RunRequest Request, PluginConfiguration Configuration,
    PluginConfigurationValidationResult Validation, GenerationSource Source, MetadataTagRunMode Mode, bool Force,
    bool PreviewOnly, bool Uncertain, TagRules Rules, MetaTaggerOneTimeAction Actions)
{
    internal BaseItemKind[] IncludedItemTypes { get; } = Request.ClearGeneratedTags
        ? [] : GenerationPolicy.GetIncludedItemTypes(Configuration);

    internal bool NeedsWriteProbe => !PreviewOnly && Rules.StaleTagMode == StaleTagMode.Remove;

    internal RunPlan Resolve(LedgerAccess ledger)
    {
        var fallback = Uncertain || ledger != LedgerAccess.Available;
        var options = new MetaTaggerRunOptions
        {
            RunMode = Mode, PreviewOnly = PreviewOnly || fallback, Force = Force,
            ClearGeneratedTags = Request.ClearGeneratedTags, CleanupItemId = Request.CleanupItemId,
            ApprovedCleanupChanges = Request.ApprovedCleanupChanges
        };
        var rules = ledger != LedgerAccess.Available && Rules.StaleTagMode == StaleTagMode.Remove
            ? Rules with { StaleTagMode = StaleTagMode.Preview } : Rules;
        var grant = Request.GrantsBackfill && !options.PreviewOnly && Mode != MetadataTagRunMode.RebuildTrackingLedger;
        var profile = Request.SingleItem ? string.Empty : RunPlan.ProfileSettings(Configuration, IncludedItemTypes, rules);
        return new(options, rules, Source, grant, fallback, fallback ? MetaTaggerOneTimeAction.None : Actions, profile);
    }
}

internal sealed record RunPlan(MetaTaggerRunOptions Options, TagRules Rules, GenerationSource Source,
    bool GrantsBackfill, bool PreviewFallback, MetaTaggerOneTimeAction Actions, string SettingsProfile)
{
    // The verified baseline and effective authorizations are available only after generation preparation.
    internal string ProfileKey(GenerationPolicy.LibraryPlan generation)
    {
        var canonical = new StringBuilder();
        AppendProfileValue(canonical, "1");
        // Keep the v0.2.0 profile identity across releases so its cursors can
        // resume after import and after an offline downgrade.
        AppendProfileValue(canonical, "0.2.0");
        AppendProfileValue(canonical, ((int)Options.RunMode).ToString(CultureInfo.InvariantCulture));
        AppendProfileValue(canonical, Options.PreviewOnly ? "1" : "0");
        AppendProfileValue(canonical, Options.Force ? "1" : "0");
        if (!Options.ClearGeneratedTags)
        {
            AppendProfileValue(canonical, generation.BaselineProfile);
            AppendProfileValue(canonical, generation.AuthorizedTypes);
            AppendProfileValue(canonical, generation.Mode);
        }
        else
        {
            AppendProfileValue(canonical, "cleanup");
            AppendProfileValue(canonical, Options.CleanupItemId?.ToString("N") ?? "all");
            foreach (var itemId in (Options.ApprovedCleanupChanges?.Keys ?? []).Order(StringComparer.Ordinal))
            {
                AppendProfileValue(canonical, itemId);
            }
        }

        canonical.Append(SettingsProfile);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return "v1-" + Convert.ToHexString(hash).ToLower(CultureInfo.InvariantCulture);
    }

    // Capture the canonical settings before generation preparation updates the installation.
    internal static string ProfileSettings(PluginConfiguration configuration, BaseItemKind[] includedItemTypes, TagRules rules)
    {
        var canonical = new StringBuilder();
        var canonicalItemTypes = includedItemTypes
            .OrderBy(itemType => (int)itemType)
            .ToArray();
        AppendProfileValue(canonical, canonicalItemTypes.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var itemType in canonicalItemTypes)
        {
            AppendProfileValue(canonical, ((int)itemType).ToString(CultureInfo.InvariantCulture));
        }

        AppendProfileValue(canonical, configuration.GeneratedTagPrefix);
        AppendProfileValue(canonical, configuration.TagSeparator);
        AppendProfileValue(canonical, configuration.ManualTagPrefix);
        AppendProfileValue(canonical, configuration.EnableGenres ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableParentalRating ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableExistingTagsAsKeywords ? "1" : "0");
        if (configuration.EnableExistingTagsAsKeywords)
        {
            AppendProfileValue(canonical, configuration.MaxKeywordTagsPerItem.ToString(CultureInfo.InvariantCulture));
            var canonicalExcludedPrefixes = PluginConfigurationValidator.GetExcludedKeywordPrefixes(configuration)
                .Select(prefix => prefix.ToLowerInvariant())
                .Order(StringComparer.Ordinal)
                .ToArray();
            AppendProfileValue(canonical, canonicalExcludedPrefixes.Length.ToString(CultureInfo.InvariantCulture));
            foreach (var excludedPrefix in canonicalExcludedPrefixes)
            {
                AppendProfileValue(canonical, excludedPrefix);
            }
        }

        AppendProfileValue(canonical, configuration.EnableStudios ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableProductionCountries ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableProviderIds ? "1" : "0");
        AppendProfileValue(canonical, configuration.EnableProductionYear ? "1" : "0");
        if (configuration.EnableAudioLanguages || configuration.EnableSubtitleLanguages)
        {
            AppendProfileValue(canonical, "track-languages");
            AppendProfileValue(canonical, configuration.EnableAudioLanguages ? "1" : "0");
            AppendProfileValue(canonical, configuration.EnableSubtitleLanguages ? "1" : "0");
        }
        AppendProfileValue(canonical, configuration.IncludeParentSeriesMetadataOnEpisodes ? "1" : "0");
        AppendProfileValue(canonical, rules.ClaimLegacy ? "1" : "0");
        AppendProfileValue(canonical, ((int)rules.StaleTagMode).ToString(CultureInfo.InvariantCulture));

        return canonical.ToString();
    }

    private static void AppendProfileValue(StringBuilder builder, string value)
    {
        builder
            .Append(value.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(value)
            .Append(';');
    }
}

internal sealed record TagRules(TagFormat Format, StaleTagMode StaleTagMode, bool ClaimLegacy)
{
    internal static TagRules FromSettings(PluginConfiguration settings)
        => new(PluginConfigurationValidator.Validate(settings).Format,
            settings.StaleTagMode, settings.ClaimExistingGeneratedTagsForCleanup);
}
