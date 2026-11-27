using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Dialogs.Settings;
using HyperLauncher.ViewModels.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services.Games;

public sealed class GameUninstallFlow(
    ISettingsService settings, IGameRegistry registry, GameActionService actions, PreDownloadService preDownload,
    IDialogService dialogs, ILocalizationService localization, IToastService toasts, RunningGameGuard runningGame,
    GameUninstallSurveyService surveyService)
{
    private bool _inProgress;

    internal async Task<GameUninstallResult> InvokeAsync(InstalledGame installation)
    {
        if (_inProgress || dialogs.HasPendingConfirmation) return GameUninstallResult.Busy;

        var appCode = installation.AppCode;
        var launcher = settings.Launcher;
        var dialog = dialogs.CurrentRequest;
        if (!IsCurrent()) return GameUninstallResult.InstallationChanged;

        _inProgress = true;
        try
        {
            if (InstallLocations.IsOfficialLauncherPath(installation.InstallPath))
            {
                toasts.Show(localization["gameresource.uninstallation_failed"], ToastKind.Error);
                return GameUninstallResult.Failed;
            }

            var survey = await surveyService.LoadAsync(installation, launcher.Language);
            if (!IsCurrent()) return GameUninstallResult.InstallationChanged;
            if (!ReferenceEquals(dialog, dialogs.CurrentRequest) || dialogs.HasPendingConfirmation)
                return GameUninstallResult.Busy;

            var activeTransfer = actions.HasActiveTransfer(appCode);
            var activePreDownload = preDownload.HasActiveTransfer(appCode);
            var prompt = localization[activeTransfer || activePreDownload
                ? "gameresource.re_currently_downloading_game_confirming_uninstallation"
                : "gameresource.sure_uninstall_game"];
            var message = DestructiveMessage.Compose(prompt,
                (localization["gameresource.current_game_path"], installation.InstallPath),
                (localization["gamesetting.size_on_disk"], Humanise.Bytes(installation.SizeOnDisk)));
            if (!await dialogs.ConfirmAsync(new ConfirmRequest(localization["modal.system_prompt"], message,
                    localization["gameresource.ok"], localization["gameresource.cancel"], Destructive: true, Detail: survey)))
                return GameUninstallResult.Cancelled;
            if (!IsCurrent()) return GameUninstallResult.InstallationChanged;

            var closed = await runningGame.ConfirmClosedAsync(appCode, IsCurrent);
            if (!IsCurrent()) return GameUninstallResult.InstallationChanged;
            if (!closed) return GameUninstallResult.Cancelled;

            if (!await actions.StopTransferForUninstallAsync(appCode, activeTransfer) || !IsCurrent() ||
                !await preDownload.StopTransferForUninstallAsync(appCode, activePreDownload) || !IsCurrent() ||
                !await actions.TryUninstallAsync(installation))
            {
                toasts.Show(localization["gameresource.uninstall_game_failed"], ToastKind.Error);
                return GameUninstallResult.Failed;
            }

            if (survey is not null) surveyService.Record(installation, survey);
            toasts.Show(localization["gameresource.uninstallation_successful"], ToastKind.Success);
            return GameUninstallResult.Succeeded;
        }
        catch (Exception)
        {
            toasts.Show(localization["gameresource.uninstallation_failed"], ToastKind.Error);
            throw;
        }
        finally
        {
            _inProgress = false;
        }

        bool IsCurrent() => settings.Launcher.Publisher == launcher.Publisher &&
                            registry.Find(appCode) is { } current && installation.HasSameIdentity(current);
    }
}

internal enum GameUninstallResult
{
    Succeeded,
    Cancelled,
    Busy,
    InstallationChanged,
    Failed,
}
