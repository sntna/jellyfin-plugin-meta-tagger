using Jellyfin.Plugin.MetaTagger.Configuration;

namespace Jellyfin.Plugin.MetaTagger;

public sealed class MetadataTagProcessor
{
    private readonly MetadataTagService _tagService;
    private readonly MetadataFingerprintService _fingerprintService;
    private readonly TagMergeService _mergeService;

    public MetadataTagProcessor(
        MetadataTagService tagService,
        MetadataFingerprintService fingerprintService,
        TagMergeService mergeService)
    {
        _tagService = tagService;
        _fingerprintService = fingerprintService;
        _mergeService = mergeService;
    }

    public MetadataTagProcessResult Process(
        MetadataTagInput input,
        PluginConfiguration configuration,
        MetaTaggerState state,
        MetaTaggerRunOptions options,
        DateTimeOffset now)
        => Process(input, configuration, state, options, TagRules.FromSettings(configuration), now);

    internal MetadataTagProcessResult Process(MetadataTagInput input, PluginConfiguration configuration,
        MetaTaggerState state, MetaTaggerRunOptions options, TagRules rules, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);

        var format = rules.Format;
        if (HasManualTag(input, format.Skip)
            || HasManualTag(input, format.Lock))
        {
            return Skipped(MetadataTagSkipReason.ManualSkip);
        }

        var generated = options.ClearGeneratedTags
            ? Array.Empty<string>()
            : _tagService.GenerateTags(input, configuration, format);
        state.Items.TryGetValue(input.ItemId, out var previous);
        var ownedTags = previous?.LastAppliedTags ?? [];
        var cleanupOwnership = options.ApprovedCleanupChanges is { } approved
            ? ownedTags.Where(tag => approved.TryGetValue(input.ItemId, out var change)
                && change.Contains(tag))
            : ownedTags;
        var merge = _mergeService.Merge(input.ExistingTags, generated, rules, cleanupOwnership);
        var fingerprint = options.ClearGeneratedTags
            ? string.Empty
            : _fingerprintService.CreateFingerprint(input, configuration, format);
        var force = options.Force || HasManualTag(input, format.Force);

        if (!options.ClearGeneratedTags
            && options.RunMode == MetadataTagRunMode.Incremental
            && !force
            && previous?.LastMetadataFingerprint == fingerprint
            && !merge.HasChangesToApply
            && merge.PreviewRemovedTags.Count == 0
            && merge.LegacyTagsClaimed.Count == 0)
        {
            return new MetadataTagProcessResult(merge, false, null, MetadataTagSkipReason.Unchanged);
        }

        var rebuildOnly = options.RunMode == MetadataTagRunMode.RebuildTrackingLedger;
        var shouldWrite = !options.PreviewOnly && !rebuildOnly && merge.HasChangesToApply;
        var finalTags = shouldWrite ? merge.FinalTags : input.ExistingTags;
        var entry = CreateEntry(input, format, generated, ownedTags, finalTags, merge, fingerprint, now,
            shouldWrite, previous);

        return new MetadataTagProcessResult(merge, shouldWrite, entry);
    }

    private static MetadataTagProcessResult Skipped(MetadataTagSkipReason reason)
    {
        return new MetadataTagProcessResult(new TagMergeResult([], [], [], []), false, null, reason);
    }

    private static MetaTaggerStateItem CreateEntry(
        MetadataTagInput input,
        TagFormat format,
        IReadOnlyCollection<string> generated,
        IEnumerable<string> ownedTags,
        IEnumerable<string> finalTags,
        TagMergeResult merge,
        string fingerprint,
        DateTimeOffset now,
        bool wroteTags,
        MetaTaggerStateItem? previous)
    {
        var finalSet = finalTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var generatedSet = generated.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A run that changed no tags must not drop records of tags this plugin wrote and still
        // generates. Something outside the plugin, such as a Jellyfin metadata refresh that
        // replaces all metadata, can remove them from the item between runs, and a record of
        // that write stays accurate. A record rebuild recomputes everything else, including
        // records of tags no longer generated, so it keeps these records too rather than
        // forfeiting the item's later restoration.
        var retainedRecords = wroteTags
            ? []
            : (previous?.LastAppliedTags ?? []).Where(generatedSet.Contains);
        var appliedTags = generated
            .Where(finalSet.Contains)
            .Concat(merge.LegacyTagsClaimed.Where(finalSet.Contains))
            .Concat(ownedTags.Where(finalSet.Contains))
            .Concat(retainedRecords)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new MetaTaggerStateItem
        {
            ItemId = input.ItemId,
            ItemPath = input.ItemPath,
            ItemType = input.ItemType,
            LastMetadataFingerprint = fingerprint,
            LastGeneratedTags = generated.ToArray(),
            LastAppliedTags = appliedTags,
            LastRunUtc = now,
            // A later run that writes nothing does not undo an earlier confirmed write.
            LastWriteUtc = wroteTags ? now : previous?.LastWriteUtc,
            PluginVersion = Plugin.PluginVersion,
            GeneratedTagPrefixAtWrite = format.GeneratedNamespace,
            ManualTagPrefixAtWrite = format.ManualNamespace,
            TagSeparatorAtWrite = format.Separator
        };
    }

    private static bool HasManualTag(MetadataTagInput input, string tag)
    {
        return input.ExistingTags.Contains(tag, StringComparer.OrdinalIgnoreCase);
    }
}
