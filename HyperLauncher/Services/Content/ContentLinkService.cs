using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.Services.Content;

public sealed class ContentLinkService(IAccountService account, ILocalizationService localization)
{
    internal static Uri AccountCentreUri(LauncherRegion region) => new(region == LauncherRegion.Global
        ? "https://user.gryphline.com/" : "https://user.hypergryph.com/");

    public async Task OpenAsync(string? url, bool needsToken) =>
        _ = await TryOpenAsync(url, needsToken).ConfigureAwait(false);

    public async Task<bool> TryOpenAsync(string? url, bool needsToken, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SafeLink.TryParse(url, out var destination)) return false;

        var link = needsToken
            ? await account.CreateBrowserSignInLinkAsync(destination, localization.Language, cancellationToken)
                .ConfigureAwait(false)
            : destination;
        cancellationToken.ThrowIfCancellationRequested();
        return SafeLink.Open(link);
    }
}
