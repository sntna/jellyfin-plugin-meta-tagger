using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTagger.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.MetaTagger;

public sealed partial class MetaTaggerRunner
{
    public async Task<MetaTaggerGenerationStatus> GetGenerationStatusAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Generation state is replaced as a copy when saved, so reading it does not wait for a run.
        InstallationState? installation;
        try
        {
            installation = _host.GetConfiguration().Installation;
        }
        catch (InvalidOperationException)
        {
            return GenerationPolicy.GenerationStatus(null);
        }

        return await _generation.StatusAsync(installation, cancellationToken).ConfigureAwait(false);
    }

    public MetaTaggerGenerationStatus ConfirmInstallation()
        => GenerationPolicy.GenerationStatus(_host.ResolveUncertainInstallation());

    private static readonly BaseItemKind[] SupportedGenerationTypes =
        [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode, BaseItemKind.Video];

    // Accepts what a query for SupportedGenerationTypes returns. MusicVideo and Trailer extend Video but are other types.
    private static bool IsSupportedItem(BaseItem item)
        => item is Movie or Series or Episode || item.GetType() == typeof(Video);

    private static string? GenerationExclusionReason(GenerationItemEligibility? eligibility) => eligibility switch
    {
        GenerationItemEligibility.BackfillRequired => "Automatic generation excludes this existing library item until Apply authorizes it.",
        GenerationItemEligibility.BaselineUnavailable or GenerationItemEligibility.InstallationUnavailable
            or GenerationItemEligibility.AuthorizationUnavailable => "Automatic generation cannot verify the saved baseline or authorization.",
        _ => null
    };
}
