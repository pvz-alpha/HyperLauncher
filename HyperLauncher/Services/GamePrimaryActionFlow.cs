using HyperLauncher.ViewModels.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services;

public sealed class GamePrimaryActionFlow(
    GameActionService actions, IGameSelectionService selection, ISettingsService settings, IDialogService dialogs,
    ILocalizationService localization, LauncherShortcutService shortcuts, IToastService toasts,
    RunningGameGuard runningGame)
{
    public Task InvokeAsync(Game game)
    {
        if (selection.CurrentGame?.AppCode != game.AppCode) return Task.CompletedTask;

        return actions.CurrentState switch
        {
            MainButtonState.DownloadGame => InstallAsync(game),
            MainButtonState.UpdateGame => UpdateAsync(game),
            _ => actions.InvokeAsync(),
        };
    }

    private async Task InstallAsync(Game game)
    {
        var root = InstallLocations.Resolve(game, settings: settings);
        if (root is null) return;

        using var detail = new InstallConfirmDetail(game, root, settings.Launcher.CreateDesktopShortcutOnInstall,
            localization, actions);
        var answer = dialogs.ConfirmAsync(new ConfirmRequest(
            localization["gamepath.prompt"], "",
            localization["gamepath.ok"], localization["gamepath.cancel"], Detail: detail));
        var space = detail.RefreshSpaceAsync();
        if (!await answer) return;
        await space;
        if (!await actions.StartInstallAsync(game.AppCode, detail.InstallPath)) return;

        await settings.UpdateLauncherAsync(launcher =>
            launcher with { CreateDesktopShortcutOnInstall = detail.CreateDesktopShortcut });
        if (!detail.CreateDesktopShortcut) return;
        if (!await shortcuts.CreateAsync(game.AppCode))
            toasts.Show(localization["mainBtn.toast.shortcutFailed"], ToastKind.Warning);
    }

    private async Task UpdateAsync(Game game)
    {
        var appCode = game.AppCode;
        if (!await runningGame.ConfirmClosedAsync(appCode) || selection.CurrentGame?.AppCode != appCode) return;

        var estimate = await actions.EstimateUpdateAsync();
        if (selection.CurrentGame?.AppCode != appCode) return;
        if (estimate is { } available && available.AppCode == appCode)
        {
            var detail = UpdateConfirmDetail.From(available, localization);
            if (!await dialogs.ConfirmAsync(new ConfirmRequest(
                    localization["update.confirm.title"], "",
                    localization["update.confirm.ok"], localization["update.confirm.cancel"],
                    Detail: detail, CanConfirm: available.IsSufficient))) return;
        }

        await actions.StartUpdateAsync(appCode, estimate?.TargetVersion);
    }
}
