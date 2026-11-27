using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperLauncher.Services.Accounts;

public sealed class CharacterBindingService(
    ISettingsService settings, IAccountService account, IGameSelectionService selection, IContentService content,
    IDialogService dialogs, ILocalizationService localization, IToastService toasts)
{
    public bool CanBind(string? appCode)
        => settings.Launcher.Publisher == LauncherRegion.Global &&
           account.CurrentUser is { IsSignedIn: true, Token.Length: > 0 } &&
           appCode is not null && KnownGames.PublisherAppCode(appCode, LauncherRegion.Global) is not null;

    public static GameRoleBinding? FindBinding(LauncherSettings launcher, UserInfo? user, string? appCode) =>
        launcher.Publisher == LauncherRegion.Global && user is { IsSignedIn: true } && appCode is not null
            ? launcher.GameRoleBindings.FirstOrDefault(binding =>
                binding.UserId == user.UserId && binding.AppCode == appCode)
            : null;

    public static GameAccount? ForRequest(GameRoleBinding? binding) =>
        binding is null ? null : new GameAccount { Uid = binding.Uid, RoleId = binding.RoleId };

    public async Task ChooseAsync()
    {
        var user = account.CurrentUser;
        var appCode = selection.CurrentGame?.AppCode;
        if (user is null || appCode is null || !CanBind(appCode)) return;

        var accounts = await content.LoadGameAccountsAsync(appCode);
        if (!IsCurrent()) return;
        if (accounts is null)
        {
            toasts.Show(localization["dashboard.load_failed"], ToastKind.Warning);
            return;
        }

        var roles = accounts.Where(role => !string.IsNullOrWhiteSpace(role.Uid))
            .DistinctBy(role => (role.Uid, role.RoleId)).ToArray();
        if (roles.Length == 0)
        {
            await dialogs.ConfirmAsync(new ConfirmRequest(localization["dashboard.bind_character"],
                localization["dashboard.no_character_found_notice"], ShowCancel: false));
            return;
        }

        var binding = FindBinding(settings.Launcher, user, appCode);
        var detail = new CharacterChoiceDetail(
            [.. roles.Select(role => string.Join(" · ", new[] { role.ServerName, role.Nickname, role.Uid }
                .Where(static value => !string.IsNullOrWhiteSpace(value))))])
        {
            SelectedIndex = Math.Max(0, Array.FindIndex(roles, role => role.Uid == binding?.Uid && role.RoleId == binding?.RoleId)),
        };

        if (!await dialogs.ConfirmAsync(new ConfirmRequest(localization["dashboard.bind_character"],
                localization["dashboard.multiple_server_character_selection"], Detail: detail)) ||
            !IsCurrent() || (uint)detail.SelectedIndex >= (uint)roles.Length)
            return;

        var chosen = roles[detail.SelectedIndex];
        await settings.UpdateLauncherAsync(launcher => launcher with
        {
            GameRoleBindings =
            [
                .. launcher.GameRoleBindings.Where(item => item.UserId != user.UserId || item.AppCode != appCode),
                new GameRoleBinding(user.UserId, appCode, chosen.Uid!, chosen.RoleId),
            ],
        });
        if (IsCurrent()) toasts.Show(localization["dashboard.character_binding_success"], ToastKind.Success);

        bool IsCurrent() =>
            CanBind(appCode) && selection.CurrentGame?.AppCode == appCode &&
            account.CurrentUser is { } active && active.UserId == user.UserId && active.Token == user.Token;
    }
}
