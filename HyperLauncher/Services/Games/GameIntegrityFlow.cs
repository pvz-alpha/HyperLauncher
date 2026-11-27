using HyperLauncher.Services.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services.Games;

public sealed class GameIntegrityFlow(
    IGameActionService actions, PreDownloadService preDownload, IDialogService dialogs,
    ILocalizationService localization)
{
    public async Task StartAsync(string appCode)
    {
        if (!CanStart(appCode)) return;

        var confirmed = await dialogs.ConfirmAsync(
            localization["game.one_click_repair_reminder"],
            localization["game.scan_currently_installed_game_performed_confirm_missing"],
            localization["game.start_repair"],
            localization["modal.cancel"]);
        if (!confirmed || !CanStart(appCode)) return;

        await actions.StartIntegrityCheckAsync(appCode);
    }

    private bool CanStart(string appCode) => appCode.Length != 0 && actions.CanStartIntegrityCheck(appCode) &&
        !preDownload.IsBusyFor(appCode);
}
