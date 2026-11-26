using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.Services;

public sealed class ContentLinkService(IAccountService account, ILocalizationService localization)
{
    internal static Uri AccountCentreUri(LauncherRegion region) => new(region == LauncherRegion.Global
        ? "https://user.gryphline.com/" : "https://user.hypergryph.com/");

    public async Task OpenAsync(string? url, bool needsToken)
    {
        if (!SafeLink.TryParse(url, out var destination)) return;

        var link = needsToken
            ? await account.CreateBrowserSignInLinkAsync(destination, localization.Language).ConfigureAwait(false)
            : destination;
        SafeLink.Open(link);
    }
}
