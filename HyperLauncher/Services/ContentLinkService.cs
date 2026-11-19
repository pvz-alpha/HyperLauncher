using HyperSDK.Abstractions;

namespace HyperLauncher.Services;

public sealed class ContentLinkService(IAccountService account, ILocalizationService localization)
{
    public async Task OpenAsync(string? url, bool needsToken)
    {
        if (!SafeLink.TryParse(url, out var destination)) return;

        var link = needsToken
            ? await account.CreateBrowserSignInLinkAsync(destination, localization.Language).ConfigureAwait(false)
            : destination;
        SafeLink.Open(link);
    }
}
