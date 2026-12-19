using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Common.Extensions;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class Plugin
{
    private readonly Lock _configurationGate = new();
    private InstallationState _installation = null!;

    internal InstallationState SaveGenerationState(Guid installationId, GenerationState generation)
    {
        lock (_configurationGate)
        {
            if (_installation.InstallationId != installationId || _installation.Origin == InstallationOrigin.Uncertain
                || !generation.IsValid)
            {
                throw new InvalidOperationException("Generation authorization is unavailable for this installation.");
            }
            var installation = _installation.Copy();
            installation.Generation = generation.Copy();
            var configuration = PluginConfigurationValidator.Sanitize(Configuration);
            configuration.Installation = installation.Copy();
            SaveConfigurationAtomically(configuration);
            _installation = installation;
            Configuration.Installation = installation.Copy();
            return installation.Copy();
        }
    }

    // Applies a dashboard draft onto the current settings. Invalid input writes nothing. The installation
    // record, run summary and unrequested next-run actions stay as the server holds them.
    internal MetaTaggerSettingsSaveResult SaveSettings(PluginConfiguration draft, MetaTaggerNextRunActionRequests nextRunActions)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(nextRunActions);
        var validation = PluginConfigurationValidator.Validate(draft);
        if (!validation.IsValid)
        {
            return new MetaTaggerSettingsSaveResult { Errors = validation.FieldErrors };
        }

        lock (_configurationGate)
        {
            var current = Configuration;
            var saved = PluginConfigurationValidator.Sanitize(draft, validation);
            saved.Installation = _installation.Copy();
            saved.ConfigurationRevision = Guid.NewGuid().ToString("N");
            saved.LastRunSummaryText = current.LastRunSummaryText;
            saved.ForceFullScanOnNextRun = nextRunActions.ForceFullScanOnNextRun ?? current.ForceFullScanOnNextRun;
            saved.RebuildTrackingLedgerOnNextRun = nextRunActions.RebuildTrackingLedgerOnNextRun ?? current.RebuildTrackingLedgerOnNextRun;
            saved.ClaimExistingGeneratedTagsOnNextRun = nextRunActions.ClaimExistingGeneratedTagsOnNextRun
                ?? current.ClaimExistingGeneratedTagsOnNextRun;
            // An action this save leaves alone keeps its marker, so a run that used it can still clear it.
            if (nextRunActions.ForceFullScanOnNextRun is null) { saved.ForceFullScanRequest = current.ForceFullScanRequest; }
            if (nextRunActions.RebuildTrackingLedgerOnNextRun is null) { saved.RebuildTrackingLedgerRequest = current.RebuildTrackingLedgerRequest; }
            if (nextRunActions.ClaimExistingGeneratedTagsOnNextRun is null) { saved.ClaimExistingGeneratedTagsRequest = current.ClaimExistingGeneratedTagsRequest; }
            SaveConfigurationAtomically(saved);
            Configuration = saved;
            ConfigurationChanged?.Invoke(this, saved);
            return new MetaTaggerSettingsSaveResult
            {
                ConfigurationRevision = saved.ConfigurationRevision,
                Settings = PluginConfigurationValidator.Sanitize(saved)
            };
        }
    }

    // Runs mark next-run actions used under the same lock as saves, so neither overwrites the other.
    internal void PublishRunConfiguration(MetaTaggerRunConfigurationPublication publication)
    {
        lock (_configurationGate)
        {
            var mutation = publication.ApplyTo(Configuration);
            try
            {
                SaveConfigurationAtomically(PrepareConfiguration(Configuration));
            }
            catch
            {
                mutation.RestoreAcknowledgedActions();
                throw;
            }
        }
    }

    internal InstallationState ResolveUncertainInstallation()
    {
        lock (_configurationGate)
        {
            if (_installation.Origin != InstallationOrigin.Uncertain)
            {
                throw new InvalidOperationException("This installation does not need a migration record.");
            }
            // An administrator confirming an existing library proves nothing about the
            // settings an earlier installation ran with, so nothing is pre-authorized.
            var installation = new InstallationState
            {
                InstallationId = _installation.InstallationId,
                MigrationVersion = 1,
                Origin = InstallationOrigin.Established,
                PriorGenerationEligibility = new GenerationEligibility
                {
                    IncludedItemTypes = [], ConfiguredApply = false, ApplyTask = false, PostScanApply = false
                }
            };
            ValidateInstallation(installation);
            var configuration = PluginConfigurationValidator.Sanitize(Configuration);
            configuration.Installation = installation.Copy();
            SaveConfigurationAtomically(configuration);
            _installation = installation;
            Configuration.Installation = installation.Copy();
            return installation.Copy();
        }
    }

    private PluginConfiguration PrepareConfiguration(PluginConfiguration configuration)
    {
        var sanitized = PluginConfigurationValidator.Sanitize(configuration);
        sanitized.Installation = _installation.Copy();
        return sanitized;
    }

    private void InitializeConfiguration()
    {
        PluginConfiguration configuration;
        var origin = InstallationOrigin.Established;
        try
        {
            configuration = (PluginConfiguration)XmlSerializer.DeserializeFromFile(
                typeof(PluginConfiguration), ConfigurationFilePath);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            configuration = new PluginConfiguration();
            origin = HasPriorInstallationState() ? InstallationOrigin.Uncertain : InstallationOrigin.Fresh;
            if (origin == InstallationOrigin.Fresh)
            {
                configuration.PreviewOnly = false;
                configuration.RunAfterLibraryScan = true;
            }
        }

        if (configuration.Installation is { } installation)
        {
            AdoptRelocatedBaseline(installation);
            ValidateInstallation(installation);
            _installation = installation.Copy();
        }
        else
        {
            var includedTypes = new Dictionary<string, bool>
            {
                ["Movie"] = configuration.IncludeMovies,
                ["Series"] = configuration.IncludeSeries,
                ["Episode"] = configuration.IncludeEpisodes,
                ["Video"] = configuration.IncludeVideos
            };
            _installation = new InstallationState
            {
                InstallationId = Guid.NewGuid(),
                MigrationVersion = origin == InstallationOrigin.Uncertain ? 0 : 1,
                Origin = origin,
                PriorGenerationEligibility = origin == InstallationOrigin.Established
                    ? new GenerationEligibility
                    {
                        IncludedItemTypes = includedTypes.Where(type => type.Value).Select(type => type.Key).ToArray(),
                        ConfiguredApply = configuration.IsEnabled && !configuration.PreviewOnly,
                        ApplyTask = configuration.IsEnabled,
                        PostScanApply = configuration.IsEnabled && !configuration.PreviewOnly && configuration.RunAfterLibraryScan
                    }
                    : origin == InstallationOrigin.Fresh ? new GenerationEligibility
                    {
                        IncludedItemTypes = [], ConfiguredApply = false, ApplyTask = false, PostScanApply = false
                    } : null
            };
            // Persist identity and eligibility together, before exposing this installation to generation.
            SaveConfiguration(configuration);
        }

        configuration.Installation = _installation.Copy();
        Configuration = configuration;
    }

    // Builds from before the baseline item IDs moved beside the tracking ledger recorded a
    // complete baseline with no checksum. Marking it incomplete makes the next run recapture
    // and write the relocated file, seeded by the item IDs that build recorded, so membership
    // survives an item being absent from the library when that run happens. The recorded count
    // goes with it: it describes a file that does not exist yet.
    private static void AdoptRelocatedBaseline(InstallationState installation)
    {
        if (installation.Generation is { BaselineComplete: true, BaselineChecksum: null or "" } generation)
        {
            generation.BaselineComplete = false;
            generation.BaselineItemCount = null;
        }
    }

    private static void ValidateInstallation(InstallationState installation)
    {
        var eligibility = installation.PriorGenerationEligibility;
        var valid = installation.InstallationId != Guid.Empty && (installation.Origin switch
        {
            InstallationOrigin.Uncertain => installation.MigrationVersion == 0 && eligibility is null,
            InstallationOrigin.Fresh => installation.MigrationVersion == 1 && eligibility is
                { ConfiguredApply: false, ApplyTask: false, PostScanApply: false, IncludedItemTypes.Length: 0 },
            InstallationOrigin.Established => installation.MigrationVersion == 1
                && eligibility is { ConfiguredApply: not null, ApplyTask: not null, PostScanApply: not null, IncludedItemTypes: { } types }
                && types.All(type => type is "Movie" or "Series" or "Episode" or "Video")
                && (eligibility.ConfiguredApply != true || eligibility.ApplyTask == true)
                && (eligibility.PostScanApply != true || eligibility.ConfiguredApply == true),
            _ => false
        });
        if (!valid || installation.Generation is { IsValid: false })
        {
            throw new InvalidDataException("The installation migration record is incomplete or unsupported. Restore the plugin configuration before generating tags.");
        }
    }

    private bool HasPriorInstallationState()
    {
        // Jellyfin owns these files and derives their IDs from the task type names.
        Type[] taskTypes = [typeof(ScheduledTagTask), typeof(ApplyMetadataTagTask), typeof(PreviewMetadataTagTask),
            typeof(ForceFullMetadataTagScanTask), typeof(RebuildMetadataTagLedgerTask)];
        var taskFiles = taskTypes.Select(type => type.FullName!.GetMD5() + ".js").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in new[] { ApplicationPaths.ConfigurationDirectoryPath, ApplicationPaths.DataPath })
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(Path.Combine(directory, "ScheduledTasks"))
                    .Any(path => taskFiles.Contains(Path.GetFileName(path))))
                {
                    return true;
                }
            }
            catch (DirectoryNotFoundException) { }
        }

        try
        {
            if (Directory.EnumerateFileSystemEntries(ApplicationPaths.PluginConfigurationsPath, ConfigurationFileName + ".*").Any())
            {
                return true;
            }
        }
        catch (DirectoryNotFoundException) { }

        var assemblyName = Path.GetFileNameWithoutExtension(AssemblyFilePath);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(ApplicationPaths.PluginsPath)
                .Where(path => Path.GetFileName(path).Equals(assemblyName, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(path).StartsWith(assemblyName + "_", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(path).Equals(Name, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(path).StartsWith(Name + "_", StringComparison.OrdinalIgnoreCase)))
            {
                if (Directory.EnumerateFileSystemEntries(directory).Any(path => Path.GetFileName(path) is
                    "meta-tagger-state.json" or "meta-tagger-state.json.bak" or "last-run-summary.json"
                    or "last-preview-changes.json" or "run-history.json" or "runs"))
                {
                    return true;
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        return false;
    }

    private void SaveConfigurationAtomically(PluginConfiguration configuration)
    {
        var path = ConfigurationFilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            XmlSerializer.SerializeToFile(configuration, tempPath);
            using (var stream = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) { File.Delete(tempPath); }
        }
    }
}
