using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Services.Shell;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services.Games;

public sealed class GamePrimaryActionFlow(
    GameActionService actions, IGameSelectionService selection, ISettingsService settings, IDialogService dialogs,
    ILocalizationService localization, LauncherShortcutService shortcuts, IToastService toasts,
    RunningGameGuard runningGame, LauncherProtocolGate protocol, PreDownloadService preDownload,
    EndfieldDriverAdvisory driverAdvisory, GamePurchaseGate purchaseGate, IGameRegistry registry,
    BootstrapContext bootstrap)
{
    private bool _launchPromptInProgress;

    public async Task InvokeAsync(Game game) => await InvokeCoreAsync(game, actions.CurrentState);

    internal Task<bool> InvokeRequestedAsync(
        Game game, MainButtonState state, InstalledGame? installation, string? installRoot = null) =>
        InvokeCoreAsync(game, state, new RequestedTarget(installation, installRoot));

    private async Task<bool> InvokeCoreAsync(Game game, MainButtonState state, RequestedTarget? requested = null)
    {
        if (!MatchesSelection()) return false;

        var publisher = settings.Launcher.Publisher;
        var transfers = state is MainButtonState.DownloadGame or MainButtonState.UpdateGame or MainButtonState.ContinueDownload
            or MainButtonState.DownloadPaused or MainButtonState.DownloadExcept;
        if ((transfers || state == MainButtonState.StartGame) && !await purchaseGate.ConfirmAsync(game)) return false;
        if (!MatchesSelection() || settings.Launcher.Publisher != publisher) return false;
        if (transfers && !await protocol.ConfirmAsync(game.AppCode)) return false;
        if (!MatchesSelection() || settings.Launcher.Publisher != publisher) return false;

        switch (state)
        {
            case MainButtonState.DownloadGame:
                return await InstallAsync(game, publisher, requested?.InstallRoot);
            case MainButtonState.UpdateGame:
                return await UpdateAsync(game, publisher, requested?.Installation);
            case MainButtonState.StartGame:
                return await LaunchAsync(game, publisher, requested?.Installation);
            case MainButtonState.ContinueDownload or MainButtonState.DownloadPaused or MainButtonState.DownloadExcept
                when requested is not null:
                return await actions.ResumeRegisteredDownloadAsync(game.AppCode, state);
            default:
                await actions.InvokeAsync();
                return true;
        }

        bool MatchesSelection() =>
            selection.CurrentGame?.AppCode == game.AppCode && actions.CurrentState == state &&
            (requested is null || (registry.Find(game.AppCode), requested.Installation) switch
            {
                (null, null) => true,
                ({ } current, { } expected) => current.HasSameIdentity(expected),
                _ => false,
            });
    }

    private async Task<bool> LaunchAsync(Game game, LauncherRegion publisher, InstalledGame? expected)
    {
        if (_launchPromptInProgress) return false;
        _launchPromptInProgress = true;
        try
        {
            if (!await driverAdvisory.CanLaunchAsync(game.AppCode) ||
                selection.CurrentGame?.AppCode != game.AppCode || actions.CurrentState != MainButtonState.StartGame ||
                settings.Launcher.Publisher != publisher) return false;

            if (expected is not null) return await actions.LaunchRegisteredGameAsync(expected);
            await actions.InvokeAsync();
            return true;
        }
        finally
        {
            _launchPromptInProgress = false;
        }
    }

    public async Task InvokePreDownloadAsync() => await InvokePreDownloadCoreAsync();

    internal Task<bool> InvokeRequestedPreDownloadAsync(InstalledGame expected) => InvokePreDownloadCoreAsync(expected);

    private async Task<bool> InvokePreDownloadCoreAsync(InstalledGame? expected = null)
    {
        if (selection.CurrentGame is not { } game || !MatchesInstallation(game.AppCode)) return false;

        var state = preDownload.CurrentState;
        var publisher = settings.Launcher.Publisher;
        var startsDownload = PreDownloadStateMachine.ActionFor(state) is MainButtonAction.Install or MainButtonAction.Resume;
        if (expected is not null && !startsDownload) return false;
        if (startsDownload && !await protocol.ConfirmAsync(game.AppCode)) return false;
        if (selection.CurrentGame?.AppCode != game.AppCode || preDownload.CurrentState != state ||
            settings.Launcher.Publisher != publisher || !MatchesInstallation(game.AppCode)) return false;

        if (expected is not null)
            return !actions.IsBusyFor(game.AppCode) && await preDownload.StartForInstallationAsync(expected);

        await preDownload.InvokeAsync();
        return true;

        bool MatchesInstallation(string appCode) => expected is null ||
            (expected.AppCode == appCode && registry.Find(appCode) is { } current && current.HasSameIdentity(expected));
    }

    private async Task<bool> InstallAsync(Game game, LauncherRegion publisher, string? installRoot)
    {
        var root = installRoot ?? InstallLocations.Resolve(game, settings: settings);
        if (root is null) return false;

        var channel = publisher == LauncherRegion.Global ? GameChannel.Gryphline
            : bootstrap.Channel == LauncherChannel.Bilibili ? GameChannel.Bilibili : GameChannel.Official;
        using var detail = new InstallConfirmDetail(game, root, settings.Launcher.CreateDesktopShortcutOnInstall,
            localization, actions, channel);
        var answer = dialogs.ConfirmAsync(new ConfirmRequest(
            localization["gamepath.prompt"], "",
            localization["gamepath.ok"], localization["gamepath.cancel"], Detail: detail));
        var space = detail.RefreshSpaceAsync();
        if (!await answer) return false;
        await space;
        if (settings.Launcher.Publisher != publisher || selection.CurrentGame?.AppCode != game.AppCode ||
            actions.CurrentState != MainButtonState.DownloadGame) return false;
        if (detail.LinkedInstall is { } install && KnownGames.ByAppCode(game.AppCode) is { } known)
        {
            var current = await GameProbe.FindInstallForRelinkAsync(install.InstallPath, known);
            if (current != install)
            {
                toasts.Show(localization["gameresource.game_installation_not_found"], ToastKind.Warning);
                return false;
            }
            if (settings.Launcher.Publisher != publisher || selection.CurrentGame?.AppCode != game.AppCode) return false;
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
        else if (!await actions.StartInstallAsync(game.AppCode, detail.InstallPath)) return false;

        await settings.UpdateLauncherAsync(launcher =>
            launcher with { CreateDesktopShortcutOnInstall = detail.CreateDesktopShortcut });
        if (detail.CreateDesktopShortcut && !await shortcuts.CreateAsync(game.AppCode))
            toasts.Show(localization["mainBtn.toast.shortcutFailed"], ToastKind.Warning);
        return true;
    }

    private async Task<bool> UpdateAsync(Game game, LauncherRegion publisher, InstalledGame? expected)
    {
        var appCode = game.AppCode;
        var installation = Installation();
        if (!await runningGame.ConfirmClosedAsync(appCode) || !IsCurrent()) return false;

        var estimate = await actions.EstimateUpdateAsync();
        if (!IsCurrent()) return false;
        if (estimate is { } available && available.AppCode == appCode)
        {
            var detail = UpdateConfirmDetail.From(available, localization);
            if (!await dialogs.ConfirmAsync(new ConfirmRequest(
                    localization["update.confirm.title"], "",
                    localization["update.confirm.ok"], localization["update.confirm.cancel"],
                    Detail: detail, CanConfirm: available.IsSufficient))) return false;
        }

        if (!IsCurrent()) return false;
        return expected is not null
            ? await actions.StartUpdateForInstallationAsync(expected, estimate?.TargetVersion)
            : await actions.StartUpdateAsync(appCode, estimate?.TargetVersion);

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

    private sealed record RequestedTarget(InstalledGame? Installation, string? InstallRoot);
}
