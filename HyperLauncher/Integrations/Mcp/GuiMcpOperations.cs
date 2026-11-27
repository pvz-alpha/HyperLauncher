using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Shell;
using HyperLauncher.Mcp;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpOperations(
    IGameCatalogService catalog,
    IGameRegistry registry,
    IGameSelectionService selection,
    ISettingsService settings,
    IGameProcessLauncher processes,
    GameActionService actions,
    PreDownloadService preDownload,
    GamePrimaryActionFlow primaryFlow,
    GameUninstallFlow uninstallFlow,
    INavigationService navigation,
    IDialogService dialogs) : IGameMcpOperations
{
    private readonly Dictionary<(LauncherRegion Publisher, string AppCode), McpOperationResult> _lastRequests = [];
    private bool _submitting;
    private bool IsSubmissionBlocked => _submitting || dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation;

    public Task<McpGame[]> ListGamesAsync(CancellationToken cancellationToken) =>
        OnUi(() =>
        {
            var publisher = settings.Launcher.Publisher == LauncherRegion.Global ? "gryphline" : "hypergryph";
            var selected = selection.CurrentGame?.AppCode;
            return catalog.Current.Select(game =>
            {
                var active = registry.Find(game.AppCode)?.InstallPath;
                var installations = registry.FindAll(game.AppCode)
                    .Select(install => new McpInstallation(install.InstallPath, install.Version,
                        install.ChannelId, SamePath(active, install.InstallPath))).ToArray();
                return new McpGame(game.AppCode, game.DisplayName ?? game.GameName ?? game.AppCode,
                    publisher, game.AppCode == selected, installations);
            }).ToArray();
        }, cancellationToken);

    public async Task<McpGameState?> GetGameStateAsync(string appCode, bool refresh, CancellationToken cancellationToken)
    {
        if (catalog.Find(appCode) is not { } game) return null;
        appCode = game.AppCode;
        if (refresh) await actions.RefreshAsync(appCode, cancellationToken).ConfigureAwait(false);
        return await OnUi<McpGameState?>(() =>
        {
            if (catalog.Find(appCode) is null) return null;
            var installed = registry.Find(appCode);
            var main = actions.GetStatus(appCode);
            var pre = preDownload.GetStatus(appCode);
            return new McpGameState(appCode, Name(main.State), Name(pre.State), installed?.InstallPath,
                installed?.Version, processes.IsRunning(appCode), FormatProgress(main.Progress), FormatProgress(pre.Progress))
            {
                UpdateStatus = Name(actions.GetUpdateStatus(appCode)),
                LastRequest = _lastRequests.GetValueOrDefault((settings.Launcher.Publisher, appCode)),
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<McpOperationResult> StartAsync(
        string appCode, McpGameAction action, string? installPath, CancellationToken cancellationToken) =>
        SubmitAsync(appCode, action switch
        {
            McpGameAction.Install => MainButtonAction.Install,
            McpGameAction.Update => MainButtonAction.Update,
            McpGameAction.Launch => MainButtonAction.Launch,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        }, installPath, cancellationToken);

    public IReadOnlyList<McpServerTool> CreateGuiTools() =>
    [
        CreateGuiTool("select_game", "Select the game in HyperLauncher and show its home page.", SelectGameAsync),
        CreateGuiTool("pause_game_download", "Pause the active or queued main download for this game.",
            PauseGameAsync),
        CreateGuiTool("resume_game_download", "Resume a paused or interrupted main download for this game.",
            (appCode, token) => SubmitAsync(appCode, MainButtonAction.Resume, null, token)),
        GameMcpTools.ForGame("uninstall_game",
            "Request removal of the active installation. The user must confirm the installation path in HyperLauncher.",
            new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true },
            async (appCode, installPath, token) => JsonMcpTool.Result(
                await OnUi(() => SubmitUninstall(appCode, installPath), token).ConfigureAwait(false)), allowInstallPath: true),
    ];

    private static McpServerTool CreateGuiTool(
        string name, string description, Func<string, CancellationToken, Task<McpOperationResult>> action) =>
        GameMcpTools.ForGame(name, description, new ToolAnnotations { ReadOnlyHint = false },
            async (appCode, _, token) => JsonMcpTool.Result(await action(appCode, token).ConfigureAwait(false)));

    private async Task<McpOperationResult> SelectGameAsync(string appCode, CancellationToken cancellationToken) =>
        await await OnUi(async () =>
        {
            if (catalog.Find(appCode) is not { } game) return UnknownGame();
            if (IsSubmissionBlocked) return Busy();
            await selection.SelectAsync(game.AppCode, cancellationToken);
            navigation.NavigateTo(AppPage.GameHome);
            return new McpOperationResult("ok");
        }, cancellationToken);

    private async Task<McpOperationResult> PauseGameAsync(string appCode, CancellationToken cancellationToken)
    {
        if (catalog.Find(appCode) is not { } game) return UnknownGame();
        return await actions.PauseGameAsync(game.AppCode, cancellationToken).ConfigureAwait(false)
            ? new McpOperationResult("paused")
            : new McpOperationResult("invalid_state", "Only queued or actively downloading main tasks can be paused.");
    }

    private async Task<McpOperationResult> SubmitAsync(
        string appCode, MainButtonAction action, string? installPath, CancellationToken cancellationToken) =>
        await await OnUi(() => SubmitOnUiAsync(appCode, action, installPath, cancellationToken), cancellationToken);

    private async Task<McpOperationResult> SubmitOnUiAsync(
        string appCode, MainButtonAction action, string? installPath, CancellationToken cancellationToken)
    {
        if (catalog.Find(appCode) is not { } game) return UnknownGame();
        appCode = game.AppCode;
        if (IsSubmissionBlocked || actions.IsBusyFor(appCode) ||
            preDownload.IsBusyFor(appCode)) return Busy();

        string? requestedPath = null;
        if (installPath is not null && (requestedPath = NormalizePath(installPath)) is null)
            return new("invalid_install_path", "Provide a fully qualified Windows installation directory.");
        if (action == MainButtonAction.Install && requestedPath is not null &&
            (requestedPath.Length < 3 || !char.IsAsciiLetter(requestedPath[0]) || requestedPath[1] != ':'))
            return new("invalid_install_path", "Choose a local drive for a new installation.");

        _submitting = true;
        var handedOff = false;
        try
        {
            var publisher = settings.Launcher.Publisher;
            await actions.RefreshAsync(appCode, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var installed = registry.Find(appCode);
            var state = actions.GetStatus(appCode).State;
            if (settings.Launcher.Publisher != publisher || catalog.Find(appCode) is null)
                return new("state_changed", "The active publisher changed. Query list_games again.");
            if (action != MainButtonAction.Install && requestedPath is not null && !SamePath(installed?.InstallPath, requestedPath))
                return new("installation_changed", "The active installation does not match the requested path.");
            if (MainButtonStateMachine.ActionFor(state) != action)
                return new("invalid_state", $"The game state is {Name(state)}. Query get_game_status before retrying.");
            if (action is MainButtonAction.Launch or MainButtonAction.Update && installed is null)
                return new("invalid_state", "An active installed copy is required.");
            if (dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation) return Busy();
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
            _ = CompleteRequestAsync(game, state, installed, requestedPath, target, requestId);
            return accepted;
        }
        finally
        {
            if (!handedOff) _submitting = false;
        }
    }

    private async Task CompleteRequestAsync(Game game, MainButtonState state, InstalledGame? installation,
        string? installPath, (LauncherRegion, string) target, string requestId)
    {
        try
        {
            // 请求提交后沿用窗口确认；客户端断开时已排入的 GUI 任务仍由启动器管理。
            var submitted = await primaryFlow.InvokeRequestedAsync(game, state, installation, installPath);
            _lastRequests[target] = (submitted, dialogs.CurrentRequest) switch
            {
                (true, _) => new(state == MainButtonState.StartGame ? "started" : "submitted", OperationId: requestId),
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
        if (registry.Find(game.AppCode) is not { } installation)
            return new("invalid_state", "An active installed copy is required.");
        if (installPath is not null && !SamePath(installation.InstallPath, installPath))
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

    private static string Name<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    private static McpProgress? FormatProgress(DownloadState? state) =>
        state?.Progress is not { } progress ? null : new(Name(state.Step), progress.Value,
            Math.Max(0, progress.To - progress.From),
            progress.Speed is { } speed && double.IsFinite(speed) ? Math.Max(0, speed) : 0);

    private static bool SamePath(string? left, string? right) =>
        left is not null && right is not null && NormalizePath(left) is { } path &&
        string.Equals(path, NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private static string? NormalizePath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
