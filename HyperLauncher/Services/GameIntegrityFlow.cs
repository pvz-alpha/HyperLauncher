using HyperSDK.Abstractions;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services;

public sealed class GameIntegrityFlow(
    IGameActionService actions, PreDownloadService preDownload, IDialogService dialogs,
    ILocalizationService localization)
{
    public async Task StartAsync(string appCode, bool fromSettings = false)
    {
        if (string.IsNullOrEmpty(appCode) || !actions.CanStartIntegrityCheck(appCode) ||
            preDownload.IsBusyFor(appCode)) return;

        var confirmed = await dialogs.ConfirmAsync(
            localization["game.one_click_repair_reminder"],
            localization["game.scan_currently_installed_game_performed_confirm_missing"],
            localization["game.start_repair"],
            localization["modal.cancel"]);
        if (!confirmed || preDownload.IsBusyFor(appCode)) return;

        if (await actions.StartIntegrityCheckAsync(appCode) && fromSettings)
            dialogs.Close();
    }
}
