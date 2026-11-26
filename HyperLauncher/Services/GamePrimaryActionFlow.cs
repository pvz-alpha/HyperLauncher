using HyperLauncher.ViewModels.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services;

public sealed class GamePrimaryActionFlow(
    GameActionService actions, IGameSelectionService selection, ISettingsService settings, IDialogService dialogs,
    ILocalizationService localization, LauncherShortcutService shortcuts, IToastService toasts,
    RunningGameGuard runningGame, LauncherProtocolGate protocol, PreDownloadService preDownload,
    EndfieldDriverAdvisory driverAdvisory, GamePurchaseGate purchaseGate, IGameRegistry registry,
    BootstrapContext bootstrap)
{
    private bool _launchPromptInProgress;

    public async Task InvokeAsync(Game game)
    {
        if (selection.CurrentGame?.AppCode != game.AppCode) return;

        var state = actions.CurrentState;
        var publisher = settings.Launcher.Publisher;
        var transfers = state is MainButtonState.DownloadGame or MainButtonState.UpdateGame or MainButtonState.ContinueDownload
            or MainButtonState.DownloadPaused or MainButtonState.DownloadExcept;
        if ((transfers || state == MainButtonState.StartGame) && !await purchaseGate.ConfirmAsync(game)) return;
        if (selection.CurrentGame?.AppCode != game.AppCode || actions.CurrentState != state ||
            settings.Launcher.Publisher != publisher) return;
        if (transfers && !await protocol.ConfirmAsync(game.AppCode)) return;
        if (selection.CurrentGame?.AppCode != game.AppCode || actions.CurrentState != state ||
            settings.Launcher.Publisher != publisher) return;

        await (state switch
        {
            MainButtonState.DownloadGame => InstallAsync(game, publisher),
            MainButtonState.UpdateGame => UpdateAsync(game, publisher),
            MainButtonState.StartGame => LaunchAsync(game, publisher),
            _ => actions.InvokeAsync(),
        });
    }

    private async Task LaunchAsync(Game game, LauncherRegion publisher)
    {
        if (_launchPromptInProgress) return;
        _launchPromptInProgress = true;
        try
        {
            if (await driverAdvisory.CanLaunchAsync(game.AppCode) &&
                selection.CurrentGame?.AppCode == game.AppCode && actions.CurrentState == MainButtonState.StartGame &&
                settings.Launcher.Publisher == publisher)
                await actions.InvokeAsync();
        }
        finally
        {
            _launchPromptInProgress = false;
        }
    }

    public async Task InvokePreDownloadAsync()
    {
        if (selection.CurrentGame is not { } game) return;

        var state = preDownload.CurrentState;
        var publisher = settings.Launcher.Publisher;
        if (state is PreDownloadState.DownloadGame or PreDownloadState.ContinueDownload or PreDownloadState.DownloadPaused
                or PreDownloadState.DownloadExcept &&
            !await protocol.ConfirmAsync(game.AppCode))
            return;
        if (selection.CurrentGame?.AppCode == game.AppCode && preDownload.CurrentState == state &&
            settings.Launcher.Publisher == publisher)
            await preDownload.InvokeAsync();
    }

    private async Task InstallAsync(Game game, LauncherRegion publisher)
    {
        var root = InstallLocations.Resolve(game, settings: settings);
        if (root is null) return;

        var channel = publisher == LauncherRegion.Global ? GameChannel.Gryphline
            : bootstrap.Channel == LauncherChannel.Bilibili ? GameChannel.Bilibili : GameChannel.Official;
        using var detail = new InstallConfirmDetail(game, root, settings.Launcher.CreateDesktopShortcutOnInstall,
            localization, actions, channel);
        var answer = dialogs.ConfirmAsync(new ConfirmRequest(
            localization["gamepath.prompt"], "",
            localization["gamepath.ok"], localization["gamepath.cancel"], Detail: detail));
        var space = detail.RefreshSpaceAsync();
        if (!await answer) return;
        await space;
        if (settings.Launcher.Publisher != publisher || selection.CurrentGame?.AppCode != game.AppCode) return;
        if (detail.LinkedInstall is { } install && KnownGames.ByAppCode(game.AppCode) is { } known)
        {
            var current = await GameProbe.FindInstallForRelinkAsync(install.InstallPath, known);
            if (current != install)
            {
                toasts.Show(localization["gameresource.game_installation_not_found"], ToastKind.Warning);
                return;
            }
            if (settings.Launcher.Publisher != publisher || selection.CurrentGame?.AppCode != game.AppCode) return;
            await registry.RegisterAsync(new InstalledGame
            {
                AppCode = game.AppCode,
                InstallPath = install.InstallPath,
                ExecutablePath = install.ExecutablePath,
                Version = install.Version,
                ChannelId = install.ChannelId,
                Channel = install.Config?.Channel,
                SubChannel = install.Config?.SubChannel,
            });
        }
        else if (!await actions.StartInstallAsync(game.AppCode, detail.InstallPath)) return;

        await settings.UpdateLauncherAsync(launcher =>
            launcher with { CreateDesktopShortcutOnInstall = detail.CreateDesktopShortcut });
        if (!detail.CreateDesktopShortcut) return;
        if (!await shortcuts.CreateAsync(game.AppCode))
            toasts.Show(localization["mainBtn.toast.shortcutFailed"], ToastKind.Warning);
    }

    private async Task UpdateAsync(Game game, LauncherRegion publisher)
    {
        var appCode = game.AppCode;
        var installation = Installation();
        if (!await runningGame.ConfirmClosedAsync(appCode) || !IsCurrent()) return;

        var estimate = await actions.EstimateUpdateAsync();
        if (!IsCurrent()) return;
        if (estimate is { } available && available.AppCode == appCode)
        {
            var detail = UpdateConfirmDetail.From(available, localization);
            if (!await dialogs.ConfirmAsync(new ConfirmRequest(
                    localization["update.confirm.title"], "",
                    localization["update.confirm.ok"], localization["update.confirm.cancel"],
                    Detail: detail, CanConfirm: available.IsSufficient))) return;
        }

        if (IsCurrent())
            await actions.StartUpdateAsync(appCode, estimate?.TargetVersion);

        bool IsCurrent() => selection.CurrentGame?.AppCode == appCode &&
                            settings.Launcher.Publisher == publisher &&
                            actions.CurrentState == MainButtonState.UpdateGame &&
                            Installation() == installation;

        (string? Path, string? Version, string? Channel, string? SubChannel) Installation()
        {
            var current = registry.Find(appCode);
            return (current?.InstallPath, current?.Version, current?.Channel, current?.SubChannel);
        }
    }
}
