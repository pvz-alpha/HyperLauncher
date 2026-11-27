using System.Text.Json;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services.Games;

public sealed class GamePurchaseGate(
    LauncherApiClient api, RegionalAccountService accounts, ISettingsService settings, IGameRegistry registry,
    IDialogService dialogs, ILocalizationService localization, IToastService toasts)
{
    private static readonly Uri PopucomStore = new("https://user.hypergryph.com/game/popucom");
    private UserInfo? _confirmedUser;
    private DateTimeOffset _confirmedUntil;
    private bool _checking;

    public async Task<bool> ConfirmAsync(Game game)
    {
        if (KnownGames.ByAppCode(game.AppCode)?.ProductName != "POPUCOM") return true;
        var install = registry.Find(game.AppCode);
        var isChinaOfficial = install is null ? settings.Launcher.Publisher == LauncherRegion.China
            : GameChannel.Find(install.Channel, install.SubChannel) == GameChannel.Official;
        if (!isChinaOfficial) return true;

        var account = accounts.ForRegion(LauncherRegion.China);
        if (account.CurrentUser is not { IsSignedIn: true } user)
        {
            dialogs.Show(new DialogRequest.Login(LauncherRegion.China));
            return false;
        }
        if (_checking) return false;
        if (ReferenceEquals(_confirmedUser, user) && DateTimeOffset.UtcNow < _confirmedUntil)
            return true;

        _checking = true;
        try
        {
            var paid = await ReadAsync();
            if (!ReferenceEquals(account.CurrentUser, user)) return false;
            if (paid == false)
            {
                var message = localization["purchase.game_single_player_buyout_system_complete_purchase"]
                    .Replace("%1", "", StringComparison.Ordinal).Replace("%2", "", StringComparison.Ordinal);
                if (!await dialogs.ConfirmAsync(new ConfirmRequest(localization["purchase.prompt"], message,
                        localization["purchase.check_purchase_state"], localization["modal.cancel"],
                        Detail: new PurchaseLinkDetail(localization["purchase.go_purchase"], OpenStoreAsync))) ||
                    !ReferenceEquals(account.CurrentUser, user)) return false;

                paid = await ReadAsync();
            }
            if (!ReferenceEquals(account.CurrentUser, user)) return false;
            if (paid != true)
            {
                toasts.Show(localization[paid == false
                    ? "purchase.haven_t_purchased_game_yet_status_synchronization" : "error.unknown"], ToastKind.Warning);
                return false;
            }
            _confirmedUser = user;
            _confirmedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
            return true;
        }
        finally
        {
            _checking = false;
        }

        async Task OpenStoreAsync()
        {
            if (!ReferenceEquals(account.CurrentUser, user)) return;
            try
            {
                var link = await account.CreateBrowserSignInLinkAsync(PopucomStore, localization.Language);
                if (ReferenceEquals(account.CurrentUser, user)) SafeLink.Open(link);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (ReferenceEquals(account.CurrentUser, user)) SafeLink.Open(PopucomStore);
            }
        }

        async Task<bool?> ReadAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                return (await api.GetGamePurchaseAsync(game.AppCode, timeout.Token)).IsPaid;
            }
            catch (Exception ex) when (ex is LauncherApiException or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                return null;
            }
        }
    }
}
