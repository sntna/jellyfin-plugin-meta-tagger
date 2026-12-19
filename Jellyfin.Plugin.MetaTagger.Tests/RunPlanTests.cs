using Jellyfin.Plugin.MetaTagger.Configuration;
using Xunit;

namespace Jellyfin.Plugin.MetaTagger.Tests;

public sealed class RunPlanTests
{
    [Fact]
    public void DailyRebuildTakesPrecedenceOverForceAndConsumesTheClaim()
    {
        var saved = new PluginConfiguration
        {
            RebuildTrackingLedgerOnNextRun = true, ForceFullScanOnNextRun = true,
            ClaimExistingGeneratedTagsOnNextRun = true, PreviewOnly = false
        };

        var plan = RunRequest.Daily.Bind(saved).Resolve(LedgerAccess.Available);

        Assert.Equal(MetadataTagRunMode.RebuildTrackingLedger, plan.Options.RunMode);
        Assert.True(plan.Options.Force);
        Assert.False(plan.Options.PreviewOnly);
        Assert.False(plan.GrantsBackfill);
        Assert.True(plan.Rules.ClaimLegacy);
        Assert.Equal(MetaTaggerOneTimeAction.Rebuild | MetaTaggerOneTimeAction.Claim, plan.Actions);
    }

    [Fact]
    public void PostScanUsesSavedModeAndPendingClaimWithoutConsumingActions()
    {
        var plan = RunRequest.PostScan.Bind(PendingActions()).Resolve(LedgerAccess.Available);

        Assert.Equal(GenerationSource.PostScan, plan.Source);
        Assert.Equal(MetadataTagRunMode.Incremental, plan.Options.RunMode);
        Assert.False(plan.Options.Force);
        Assert.False(plan.Options.PreviewOnly);
        Assert.True(plan.Rules.ClaimLegacy);
        Assert.False(plan.GrantsBackfill);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Fact]
    public void ApplyOverridesSavedPreviewAndUsesApplyTaskEligibility()
    {
        var saved = PendingActions();
        saved.PreviewOnly = true;
        saved.DefaultRunMode = MetadataTagRunMode.FullScan;
        var plan = RunRequest.Apply.Bind(saved).Resolve(LedgerAccess.Available);

        Assert.Equal(GenerationSource.ApplyTask, plan.Source);
        Assert.Equal(MetadataTagRunMode.FullScan, plan.Options.RunMode);
        Assert.False(plan.Options.PreviewOnly);
        Assert.True(plan.GrantsBackfill);
        Assert.False(plan.Rules.ClaimLegacy);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Fact]
    public void PreviewIgnoresPendingMaintenanceAndPreservesTheValidatedFormat()
    {
        var saved = PendingActions();
        saved.TagSeparator = " / ";
        var plan = RunRequest.Preview.Bind(saved).Resolve(LedgerAccess.Available);
        saved.TagSeparator = ":";

        Assert.Equal(new TagFormat("meta/", "manual/", "/"), plan.Rules.Format);
        Assert.Equal(MetadataTagRunMode.Incremental, plan.Options.RunMode);
        Assert.True(plan.Options.PreviewOnly);
        Assert.False(plan.GrantsBackfill);
        Assert.False(plan.Rules.ClaimLegacy);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Fact]
    public void CheckAllCanWriteWithoutGrantingBackfill()
    {
        var plan = RunRequest.CheckAll.Bind(PendingActions()).Resolve(LedgerAccess.Available);

        Assert.Equal(MetadataTagRunMode.FullScan, plan.Options.RunMode);
        Assert.True(plan.Options.Force);
        Assert.False(plan.Options.PreviewOnly);
        Assert.False(plan.GrantsBackfill);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Fact]
    public void RebuildOnlyUpdatesPluginRecords()
    {
        var plan = RunRequest.Rebuild.Bind(PendingActions()).Resolve(LedgerAccess.Available);

        Assert.Equal(MetadataTagRunMode.RebuildTrackingLedger, plan.Options.RunMode);
        Assert.True(plan.Options.PreviewOnly);
        Assert.False(plan.GrantsBackfill);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Fact]
    public void RemovalUsesOnlyApprovedRecordsEvenWhenLegacyClaimIsEnabled()
    {
        var saved = new PluginConfiguration { ClaimExistingGeneratedTagsForCleanup = true };
        var plan = RunRequest.Removal(null, [new() { ItemId = "movie", RemovedTags = ["old"] }])
            .Bind(saved).Resolve(LedgerAccess.Available);

        Assert.True(plan.Options.ClearGeneratedTags);
        Assert.False(plan.Options.PreviewOnly);
        Assert.Equal(StaleTagMode.Remove, plan.Rules.StaleTagMode);
        Assert.False(plan.Rules.ClaimLegacy);
        Assert.False(plan.GrantsBackfill);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Fact]
    public void SingleApplyGrantsWithoutClaimingLegacyTagsOrUsingMaintenance()
    {
        var saved = PendingActions();
        saved.ClaimExistingGeneratedTagsForCleanup = true;
        var plan = RunRequest.ItemApply.Bind(saved).Resolve(LedgerAccess.Available);

        Assert.True(plan.Options.Force);
        Assert.True(plan.GrantsBackfill);
        Assert.False(plan.Rules.ClaimLegacy);
        Assert.Equal(MetaTaggerOneTimeAction.None, plan.Actions);
    }

    [Theory]
    [InlineData(true, StaleTagMode.Remove)]
    [InlineData(false, StaleTagMode.Preview)]
    public void FallbackPreventsGrantsAndAcknowledgement(bool uncertain, StaleTagMode stale)
    {
        var saved = TestInstallation.Established(PendingActions());
        saved.StaleTagMode = StaleTagMode.Remove;
        saved.Installation!.Origin = uncertain ? InstallationOrigin.Uncertain : InstallationOrigin.Established;
        var ledger = uncertain ? LedgerAccess.Available : LedgerAccess.WriteFailed;

        var plan = RunRequest.Apply.Bind(saved).Resolve(ledger);

        Assert.True(plan.Options.PreviewOnly);
        Assert.False(plan.GrantsBackfill);
        Assert.Equal(stale, plan.Rules.StaleTagMode);
        Assert.Equal(MetaTaggerOneTimeAction.None, RunRequest.Daily.Bind(saved).Resolve(ledger).Actions);
    }

    private static PluginConfiguration PendingActions() => new()
    {
        PreviewOnly = false, ForceFullScanOnNextRun = true,
        RebuildTrackingLedgerOnNextRun = true, ClaimExistingGeneratedTagsOnNextRun = true
    };
}
