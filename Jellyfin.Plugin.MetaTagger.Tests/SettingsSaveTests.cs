using Jellyfin.Plugin.MetaTagger.Configuration;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed partial class MetaTaggerRunnerTests
{
    [Theory]
    [InlineData("me\u0085ta", ":", "manual", new[] { "GeneratedTagPrefix" })]
    [InlineData("meta", ":", "man\u0085ual", new[] { "ManualTagPrefix" })]
    [InlineData("meta", ":\u0085:", "manual", new[] { "TagSeparator" })]
    [InlineData("meta", "", "manual", new[] { "TagSeparator" })]
    [InlineData(" ", ":", "manual", new[] { "GeneratedTagPrefix" })]
    [InlineData("tags", ":", "TAGS", new[] { "GeneratedTagPrefix", "ManualTagPrefix" })]
    public void SaveSettings_InvalidNamespace_ReturnsFieldErrorsAndWritesNothing(
        string generatedPrefix, string separator, string manualPrefix, string[] fields)
    {
        var plugin = CreatePersistedPlugin();
        var stored = File.ReadAllBytes(plugin.ConfigurationFilePath);
        var revision = plugin.Configuration.ConfigurationRevision;
        var draft = PluginConfigurationValidator.Sanitize(plugin.Configuration);
        draft.MaxItemsPerRun = 7;
        draft.GeneratedTagPrefix = generatedPrefix;
        draft.TagSeparator = separator;
        draft.ManualTagPrefix = manualPrefix;

        var response = SettingsController(plugin).SaveSettings(new MetaTaggerSettingsSaveRequest { Settings = draft });

        var rejected = Assert.IsType<MetaTaggerSettingsSaveResult>(Assert.IsType<BadRequestObjectResult>(response.Result).Value);
        Assert.Equal(fields, rejected.Errors.Select(error => error.Field));
        Assert.All(rejected.Errors, error => Assert.NotEmpty(error.Message));
        Assert.Null(rejected.ConfigurationRevision);
        Assert.Equal(stored, File.ReadAllBytes(plugin.ConfigurationFilePath));
        Assert.Equal(revision, plugin.Configuration.ConfigurationRevision);
        Assert.Equal(0, plugin.Configuration.MaxItemsPerRun);
        Assert.Equal(0, CreatePersistedPlugin().Configuration.MaxItemsPerRun);
    }

    [Fact]
    public void SaveSettings_ValidDraft_StoresItOverServerFieldsAndReturnsTheNewRevision()
    {
        var plugin = CreatePersistedPlugin();
        var previous = plugin.Configuration.ConfigurationRevision;
        var installationId = plugin.Configuration.Installation!.InstallationId;
        var draft = new PluginConfiguration
        {
            GeneratedTagPrefix = "custom:", MaxItemsPerRun = 7,
            ConfigurationRevision = "draft-revision", LastRunSummaryText = "draft summary", Installation = null
        };

        var response = SettingsController(plugin).SaveSettings(new MetaTaggerSettingsSaveRequest { Settings = draft });

        var saved = Assert.IsType<MetaTaggerSettingsSaveResult>(response.Value);
        Assert.Empty(saved.Errors);
        var restarted = CreatePersistedPlugin().Configuration;
        Assert.NotEqual(previous, saved.ConfigurationRevision);
        Assert.NotEqual("draft-revision", saved.ConfigurationRevision);
        Assert.Equal(restarted.ConfigurationRevision, saved.ConfigurationRevision);
        Assert.Equal(plugin.Configuration.ConfigurationRevision, saved.ConfigurationRevision);
        Assert.Equal(saved.ConfigurationRevision, saved.Settings!.ConfigurationRevision);
        Assert.Equal("custom", saved.Settings.GeneratedTagPrefix);
        Assert.Equal("custom", restarted.GeneratedTagPrefix);
        Assert.Equal(7, restarted.MaxItemsPerRun);
        Assert.Equal("No runs recorded.", restarted.LastRunSummaryText);
        Assert.Equal(installationId, restarted.Installation!.InstallationId);
    }

    [Theory]
    [InlineData("force")]
    [InlineData("rebuild")]
    [InlineData("claim")]
    public async Task SaveSettings_DuringARunThatUsesANextRunAction_KeepsTheSaveAndTheUsedAction(string action)
    {
        var plugin = CreatePersistedPlugin();
        var controller = SettingsController(plugin);
        var draft = PluginConfigurationValidator.Sanitize(plugin.Configuration);
        Assert.Empty(controller.SaveSettings(new MetaTaggerSettingsSaveRequest
        {
            Settings = draft, NextRunActions = NextRunAction(action, true)
        }).Value!.Errors);
        Assert.True(NextRunActionValue(plugin.Configuration, action));
        var host = new PersistedConfigurationHost(plugin, [new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid() }]);
        string? duringRun = null;
        host.BeforeQuery = () =>
        {
            host.BeforeQuery = null;
            var edited = PluginConfigurationValidator.Sanitize(plugin.Configuration);
            edited.GeneratedTagPrefix = "during-run";
            duringRun = controller.SaveSettings(new MetaTaggerSettingsSaveRequest { Settings = edited }).Value!.ConfigurationRevision;
        };

        await CreateRunner(host).RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);

        var restarted = CreatePersistedPlugin().Configuration;
        Assert.NotNull(duringRun);
        Assert.Equal(duringRun, restarted.ConfigurationRevision);
        Assert.Equal("during-run", restarted.GeneratedTagPrefix);
        Assert.False(NextRunActionValue(restarted, action));
        Assert.NotEqual("No runs recorded.", restarted.LastRunSummaryText);
    }

    [Fact]
    public async Task SaveSettings_AfterARunUsedANextRunAction_DoesNotTurnItBackOnFromTheDraft()
    {
        var plugin = CreatePersistedPlugin();
        var controller = SettingsController(plugin);
        controller.SaveSettings(new MetaTaggerSettingsSaveRequest
        {
            Settings = PluginConfigurationValidator.Sanitize(plugin.Configuration),
            NextRunActions = new() { ForceFullScanOnNextRun = true }
        });
        // The page loaded this while the action was on, and its draft still says so.
        var draft = PluginConfigurationValidator.Sanitize(plugin.Configuration);
        Assert.True(draft.ForceFullScanOnNextRun);
        await CreateRunner(new PersistedConfigurationHost(plugin, [new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid() }]))
            .RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);
        Assert.False(plugin.Configuration.ForceFullScanOnNextRun);
        draft.MaxItemsPerRun = 5;

        var saved = controller.SaveSettings(new MetaTaggerSettingsSaveRequest { Settings = draft }).Value!;

        var restarted = CreatePersistedPlugin().Configuration;
        Assert.False(saved.Settings!.ForceFullScanOnNextRun);
        Assert.False(restarted.ForceFullScanOnNextRun);
        Assert.Equal(5, restarted.MaxItemsPerRun);
    }

    [Theory]
    [InlineData("force", true, false)]
    [InlineData("rebuild", false, true)]
    public async Task SaveSettings_RequestDuringARun_StaysOnWhileTheRunClearsOnlyTheRequestItUsed(
        string requested, bool expectedForce, bool expectedRebuild)
    {
        var plugin = CreatePersistedPlugin();
        var controller = SettingsController(plugin);
        controller.SaveSettings(new MetaTaggerSettingsSaveRequest
        {
            Settings = PluginConfigurationValidator.Sanitize(plugin.Configuration),
            NextRunActions = new() { ForceFullScanOnNextRun = true }
        });
        var host = new PersistedConfigurationHost(plugin, [new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid() }]);
        host.BeforeQuery = () =>
        {
            host.BeforeQuery = null;
            controller.SaveSettings(new MetaTaggerSettingsSaveRequest
            {
                Settings = PluginConfigurationValidator.Sanitize(plugin.Configuration),
                NextRunActions = NextRunAction(requested, true)
            });
        };

        await CreateRunner(host).RunLibraryAsync(RunRequest.Daily, new NoOpProgress(), CancellationToken.None);

        var restarted = CreatePersistedPlugin().Configuration;
        Assert.Equal(expectedForce, restarted.ForceFullScanOnNextRun);
        Assert.Equal(expectedRebuild, restarted.RebuildTrackingLedgerOnNextRun);
    }

    [Fact]
    public void SaveSettings_RequestOff_TurnsOffOnlyThatAction()
    {
        var plugin = CreatePersistedPlugin();
        var controller = SettingsController(plugin);
        controller.SaveSettings(new MetaTaggerSettingsSaveRequest
        {
            Settings = PluginConfigurationValidator.Sanitize(plugin.Configuration),
            NextRunActions = new() { ForceFullScanOnNextRun = true, ClaimExistingGeneratedTagsOnNextRun = true }
        });
        Assert.True(plugin.Configuration.ForceFullScanOnNextRun);

        controller.SaveSettings(new MetaTaggerSettingsSaveRequest
        {
            Settings = PluginConfigurationValidator.Sanitize(plugin.Configuration),
            NextRunActions = new() { ForceFullScanOnNextRun = false }
        });

        var restarted = CreatePersistedPlugin().Configuration;
        Assert.False(restarted.ForceFullScanOnNextRun);
        Assert.True(restarted.ClaimExistingGeneratedTagsOnNextRun);
    }

    // A run marks a used action while a save writes, or a save arrives while a run writes. The second
    // waits for the first, and the stored configuration keeps the save, the run summary and the used action.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaveSettings_WhileARunPublishes_WaitsAndKeepsBothChanges(bool saveWritesFirst)
    {
        var serializer = new PersistedXmlSerializer();
        var plugin = CreatePersistedPlugin(serializer);
        var controller = SettingsController(plugin);
        controller.SaveSettings(new MetaTaggerSettingsSaveRequest
        {
            Settings = PluginConfigurationValidator.Sanitize(plugin.Configuration),
            NextRunActions = new() { ForceFullScanOnNextRun = true }
        });
        var runStart = plugin.Configuration;
        var draft = PluginConfigurationValidator.Sanitize(runStart);
        draft.MaxItemsPerRun = 5;
        Action save = () => controller.SaveSettings(new MetaTaggerSettingsSaveRequest { Settings = draft });
        Action publish = () => plugin.PublishRunConfiguration(
            new MetaTaggerRunConfigurationPublication(runStart, "run summary", MetaTaggerOneTimeAction.Force));
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        serializer.OnWrite = () =>
        {
            serializer.OnWrite = null;
            writing.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var first = Task.Run(saveWritesFirst ? save : publish);
        Assert.True(writing.Wait(TimeSpan.FromSeconds(10)));
        var second = Task.Run(saveWritesFirst ? publish : save);
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(500))));
        release.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        var restarted = CreatePersistedPlugin().Configuration;
        Assert.Equal(5, restarted.MaxItemsPerRun);
        Assert.False(restarted.ForceFullScanOnNextRun);
        Assert.Equal("run summary", restarted.LastRunSummaryText);
        Assert.Equal(restarted.ConfigurationRevision, plugin.Configuration.ConfigurationRevision);
        Assert.False(plugin.Configuration.ForceFullScanOnNextRun);
    }

    [Fact]
    public void SaveSettings_FailedWrite_KeepsTheCurrentSettings()
    {
        var serializer = new PersistedXmlSerializer();
        var plugin = CreatePersistedPlugin(serializer);
        var stored = File.ReadAllBytes(plugin.ConfigurationFilePath);
        var current = plugin.Configuration;
        var draft = PluginConfigurationValidator.Sanitize(current);
        draft.MaxItemsPerRun = 7;
        serializer.FailWrites = true;

        Assert.Throws<IOException>(() => SettingsController(plugin).SaveSettings(new MetaTaggerSettingsSaveRequest { Settings = draft }));

        Assert.Same(current, plugin.Configuration);
        Assert.Equal(stored, File.ReadAllBytes(plugin.ConfigurationFilePath));
    }

    private static MetaTaggerNextRunActionRequests NextRunAction(string action, bool value) => action switch
    {
        "force" => new() { ForceFullScanOnNextRun = value },
        "rebuild" => new() { RebuildTrackingLedgerOnNextRun = value },
        _ => new() { ClaimExistingGeneratedTagsOnNextRun = value }
    };

    private static bool NextRunActionValue(PluginConfiguration configuration, string action) => action switch
    {
        "force" => configuration.ForceFullScanOnNextRun,
        "rebuild" => configuration.RebuildTrackingLedgerOnNextRun,
        _ => configuration.ClaimExistingGeneratedTagsOnNextRun
    };

    private MetaTaggerDashboardController SettingsController(Plugin plugin)
        => new(new MetaTaggerStateStore(_directory), () => plugin.Configuration, plugin: plugin);
}
