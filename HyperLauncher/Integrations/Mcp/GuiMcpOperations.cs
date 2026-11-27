using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Shell;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
using HyperSDK.Mcp;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Integrations.Mcp;

/// <summary>GUI 宿主的游戏操作实现：把共享 MCP 协议动作接入主窗口确认弹窗、下载调度与桌面快捷方式反馈。</summary>
internal sealed class GuiMcpOperations(
    IGameCatalogService catalog,
    IGameRegistry registry,
    IGameSelectionService selection,
    ISettingsService settings,
    GameActionService actions,
    PreDownloadService preDownload,
    GamePrimaryActionFlow primaryFlow,
    GameIntegrityFlow integrityFlow,
    GameUninstallFlow uninstallFlow,
    LauncherShortcutService shortcuts,
    INavigationService navigation,
    IDialogService dialogs,
    GameMcpStateReader gameStates) : IGameMcpOperations
{
    private readonly Dictionary<(LauncherRegion Publisher, string AppCode), McpOperationResult> _lastRequests = [];
    private bool _submitting;

    internal bool IsSubmissionBlocked => _submitting || dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation;

    public Task<McpGame[]> ListGamesAsync(CancellationToken cancellationToken) =>
        OnUi(gameStates.ListGames, cancellationToken);

    public async Task<McpGameState?> GetGameStateAsync(string appCode, bool refresh, CancellationToken cancellationToken)
    {
        if (catalog.Find(appCode) is not { } game) return null;
        appCode = game.AppCode;
        if (refresh)
            await gameStates.RefreshGameAsync(appCode, cancellationToken).ConfigureAwait(false);
        return await OnUi(() =>
            gameStates.ReadGameState(appCode, _lastRequests.GetValueOrDefault((settings.Launcher.Publisher, appCode))),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<McpOperationResult> StartAsync(
        string appCode, McpGameAction action, string? installPath, CancellationToken cancellationToken) =>
        action == McpGameAction.Uninstall
            ? OnUi(() => SubmitUninstall(appCode, installPath), cancellationToken)
            : SubmitAsync(appCode, action, installPath, cancellationToken);

    internal async Task<McpOperationResult> CreateShortcutAsync(string appCode, CancellationToken cancellationToken) =>
        await await OnUi(async () =>
        {
            if (catalog.Find(appCode) is not { } game) return UnknownGame();
            return await shortcuts.CreateWithFeedbackAsync(game.AppCode, cancellationToken)
                ? new McpOperationResult("ok")
                : new("shortcut_failed", "The launcher could not create the desktop shortcut.");
        }, cancellationToken);

    private async Task<McpOperationResult> SubmitAsync(
        string appCode, McpGameAction action, string? installPath, CancellationToken cancellationToken) =>
        await await OnUi(() => SubmitOnUiAsync(appCode, action, installPath, cancellationToken), cancellationToken);

    private async Task<McpOperationResult> SubmitOnUiAsync(
        string appCode, McpGameAction action, string? installPath, CancellationToken cancellationToken)
    {
        if (catalog.Find(appCode) is not { } game) return UnknownGame();
        appCode = game.AppCode;
        if (IsSubmissionBlocked || IsGameBusy()) return Busy();

        string? requestedPath = null;
        if (installPath is not null && (requestedPath = GameMcpTools.NormalizeInstallPath(installPath)) is null)
            return new("invalid_install_path", "Provide a fully qualified Windows installation directory.");
        if (action == McpGameAction.Install && requestedPath is not null &&
            (requestedPath.Length < 3 || !char.IsAsciiLetter(requestedPath[0]) || requestedPath[1] != ':'))
            return new("invalid_install_path", "Choose a local drive for a new installation.");

        _submitting = true;
        var handedOff = false;
        try
        {
            var publisher = settings.Launcher.Publisher;
            if (action == McpGameAction.PreDownload) await preDownload.RefreshAsync(appCode, cancellationToken);
            else await actions.RefreshAsync(appCode, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var installed = registry.Find(appCode);
            var state = actions.GetStatus(appCode).State;
            if (settings.Launcher.Publisher != publisher || catalog.Find(appCode) is null)
                return new("state_changed", "The active publisher changed. Query list_games again.");
            if (action != McpGameAction.Install && requestedPath is not null && !GameMcpTools.SameInstallPath(installed?.InstallPath, requestedPath))
                return new("installation_changed", "The active installation does not match the requested path.");
            if (installed is null && action is McpGameAction.Launch or McpGameAction.Update or
                McpGameAction.PreDownload or McpGameAction.VerifyIntegrity)
                return new("invalid_state", "An active installed copy is required.");
            if (action == McpGameAction.PreDownload)
            {
                var preState = preDownload.GetStatus(appCode).State;
                if (PreDownloadStateMachine.ActionFor(preState) is not (MainButtonAction.Install or MainButtonAction.Resume))
                    return new("invalid_state", $"The pre-download state is {GameMcpStateReader.StateName(preState)}. Query get_game_status before retrying.");
            }
            else if (action == McpGameAction.VerifyIntegrity
                ? !integrityFlow.CanStart(appCode)
                : MainButtonStateMachine.ActionFor(state) != PrimaryActionFor(action))
            {
                return new("invalid_state", $"The game state is {GameMcpStateReader.StateName(state)}. Query get_game_status before retrying.");
            }
            if (dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation || IsGameBusy()) return Busy();
            if (GetWindow() is not { } window)
                return new("unavailable", "The launcher window is unavailable.");

            await selection.SelectAsync(appCode, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.Launcher.Publisher != publisher || selection.CurrentGame?.AppCode != appCode)
                return new("state_changed", "The launcher's selection changed. Query the current game state before retrying.");
            navigation.NavigateTo(AppPage.GameHome);
            if (!window.IsVisible || window.WindowState == WindowState.Minimized) window.ShowAndActivate();

            var requestId = Guid.NewGuid().ToString("N");
            var accepted = new McpOperationResult("accepted",
                "The launcher will show any required confirmation. Check get_game_status for the request and progress.",
                requestId);
            var target = (publisher, appCode);
            _lastRequests[target] = accepted;
            handedOff = true;
            _ = CompleteRequestAsync(game, action, state, installed, requestedPath, target, requestId);
            return accepted;
        }
        finally
        {
            if (!handedOff) _submitting = false;
        }

        bool IsGameBusy() => actions.IsBusyFor(appCode) ||
            (action != McpGameAction.Launch && preDownload.IsBusyFor(appCode));
    }

    private static MainButtonAction PrimaryActionFor(McpGameAction action) => action switch
    {
        McpGameAction.Install => MainButtonAction.Install,
        McpGameAction.Update => MainButtonAction.Update,
        McpGameAction.Launch => MainButtonAction.Launch,
        McpGameAction.ResumeDownload => MainButtonAction.Resume,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private async Task CompleteRequestAsync(Game game, McpGameAction action, MainButtonState state, InstalledGame? installation,
        string? installPath, (LauncherRegion, string) target, string requestId)
    {
        try
        {
            // 请求提交后沿用窗口确认；客户端断开时已排入的 GUI 任务仍由启动器管理。
            var submitted = action switch
            {
                McpGameAction.PreDownload => installation is not null && await primaryFlow.InvokeRequestedPreDownloadAsync(installation),
                McpGameAction.VerifyIntegrity => installation is not null && await integrityFlow.StartForInstallationAsync(installation),
                _ => await primaryFlow.InvokeRequestedAsync(game, state, installation, installPath),
            };
            _lastRequests[target] = (submitted, dialogs.CurrentRequest) switch
            {
                (true, _) => new(action == McpGameAction.Launch ? "started" : "submitted", OperationId: requestId),
                (false, DialogRequest.Login) => new("requires_sign_in", "Sign in from the launcher window and retry.", requestId),
                _ => new("not_started", "The launcher did not start the operation. Check its state or any on-screen notice.", requestId),
            };
        }
        catch (Exception error)
        {
            Trace.TraceError("MCP 游戏操作失败：{0}", error.GetType().Name);
            _lastRequests[target] = new("failed", "The launcher could not process the operation.", requestId);
        }
        finally
        {
            _submitting = false;
        }
    }

    private McpOperationResult SubmitUninstall(string appCode, string? installPath)
    {
        if (catalog.Find(appCode) is not { } game) return UnknownGame();
        if (IsSubmissionBlocked) return Busy();
        if (installPath is not null && GameMcpTools.NormalizeInstallPath(installPath) is null)
            return new("invalid_install_path", "Provide a fully qualified Windows installation directory.");
        if (registry.Find(game.AppCode) is not { } installation)
            return new("invalid_state", "An active installed copy is required.");
        if (installPath is not null && !GameMcpTools.SameInstallPath(installation.InstallPath, installPath))
            return new("installation_changed", "The active installation does not match the requested path.");
        if (GetWindow() is not { } window)
            return new("unavailable", "The launcher window is unavailable.");

        var requestId = Guid.NewGuid().ToString("N");
        var target = (settings.Launcher.Publisher, game.AppCode);
        var accepted = new McpOperationResult("accepted",
            "Confirm the uninstall in HyperLauncher. Use get_game_status to check the result.", requestId);
        _lastRequests[target] = accepted;
        _submitting = true;
        window.ShowAndActivate();
        _ = CompleteUninstallAsync(installation, target, requestId);
        return accepted;
    }

    private async Task CompleteUninstallAsync(InstalledGame installation, (LauncherRegion, string) target, string requestId)
    {
        try
        {
            _lastRequests[target] = await uninstallFlow.InvokeAsync(installation) switch
            {
                GameUninstallResult.Succeeded => new("uninstalled", OperationId: requestId),
                GameUninstallResult.Cancelled => new("cancelled", OperationId: requestId),
                GameUninstallResult.Busy => Busy() with { OperationId = requestId },
                GameUninstallResult.InstallationChanged => new("installation_changed", "Query list_games again.", requestId),
                _ => new("failed", "The launcher could not uninstall the game.", requestId),
            };
        }
        catch (Exception error)
        {
            Trace.TraceError("MCP 卸载游戏失败：{0}", error.GetType().Name);
            _lastRequests[target] = new("failed", "The launcher could not uninstall the game.", requestId);
        }
        finally
        {
            _submitting = false;
        }
    }

    internal static MainWindow? GetWindow() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;

    private static async Task<T> OnUi<T>(Func<T> callback, CancellationToken token) =>
        await Dispatcher.UIThread.InvokeAsync(callback, DispatcherPriority.Background, token);

    private static McpOperationResult Busy() => new("busy", "The launcher is processing another action or has a dialog open.");
    private static McpOperationResult UnknownGame() => new("game_not_found", "Use an app_code returned by list_games.");
}
