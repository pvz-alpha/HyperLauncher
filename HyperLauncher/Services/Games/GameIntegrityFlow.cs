using HyperLauncher.Services.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services.Games;

public sealed class GameIntegrityFlow(
    GameActionService actions, PreDownloadService preDownload, IDialogService dialogs,
    ILocalizationService localization, IGameRegistry registry, ISettingsService settings)
{
    public async Task StartAsync(string appCode)
    {
        if (appCode.Length != 0 && registry.Find(appCode) is { } installation)
            await StartForInstallationAsync(installation);
    }

    internal async Task<bool> StartForInstallationAsync(InstalledGame installation)
    {
        var appCode = installation.AppCode;
        var publisher = settings.Launcher.Publisher;
        if (!IsCurrent() || !CanStart(appCode)) return false;

        var confirmed = await dialogs.ConfirmAsync(
            localization["game.one_click_repair_reminder"],
            localization["game.scan_currently_installed_game_performed_confirm_missing"],
            localization["game.start_repair"],
            localization["modal.cancel"]);
        if (!confirmed || !IsCurrent() || !CanStart(appCode)) return false;

        return await actions.StartIntegrityCheckForInstallationAsync(installation);

        bool IsCurrent() => settings.Launcher.Publisher == publisher &&
                            registry.Find(appCode) is { } current && installation.HasSameIdentity(current);
    }

    internal bool CanStart(string appCode) => actions.CanStartIntegrityCheck(appCode) &&
        !preDownload.IsBusyFor(appCode);
}
