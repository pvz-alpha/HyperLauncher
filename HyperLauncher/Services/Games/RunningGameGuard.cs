using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperSDK.Abstractions;

namespace HyperLauncher.Services.Games;

public sealed class RunningGameGuard(
    IGameProcessLauncher processes, IGameRegistry registry, IDialogService dialogs,
    ILocalizationService localization, IToastService toasts)
{
    public async Task<bool> ConfirmClosedAsync(string appCode, Func<bool>? isCurrent = null)
    {
        if (registry.Find(appCode) is { } game)
            await processes.ScanInstalledProcessesAsync([game]);

        if (isCurrent?.Invoke() is false) return false;
        if (!processes.IsRunning(appCode)) return true;
        var confirmed = await dialogs.ConfirmAsync(
            localization["update.confirm.title"],
            localization["download.game_process_detected_running_whether_end_game"],
            localization["download.close_game_continue"],
            localization["gameresource.cancel"]);
        if (!confirmed || isCurrent?.Invoke() is false) return false;

        if (await processes.CloseTrackedGameAsync(appCode)) return true;

        toasts.Show(localization["error.game_running"], ToastKind.Warning);
        return false;
    }
}
