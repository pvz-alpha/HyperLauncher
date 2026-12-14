using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HyperLauncher.Controls.Overlays;
using HyperLauncher.Integrations.Mcp;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Services.Shell;
using HyperLauncher.ViewModels.Shell;
using HyperLauncher.Composition;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Platform;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher
{
    /// <summary>
    /// Avalonia 应用生命周期入口：完成设置加载后再创建窗口，并在窗口显示后并行刷新账号、游戏目录和预下载状态。
    /// </summary>
    public partial class App : Application
    {
        private IDisposable? _mainViewModelActivation;
        private TrayLifecycleService? _trayLifecycle;

        public override void Initialize()
        {
            HoverTip.UseForTextTips();
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var services = AppHost.Build(Program.Bootstrap, Program.Guard);

                var settings = services.GetRequiredService<ISettingsService>();
                settings.LoadAsync().GetAwaiter().GetResult();
                ReconcileRunAtLoginRegistration(services, settings.Launcher);
                var selection = services.GetRequiredService<IGameSelectionService>();
                var catalog = services.GetRequiredService<IGameCatalogService>();
                if (Program.Activation.AppCode is { } appCode && catalog.Find(appCode) is not null)
                    selection.SelectAsync(appCode).GetAwaiter().GetResult();

                var startup = new Dictionary<string, string>
                {
                    ["start_type"] = Program.Activation.Reason.ToString(CultureInfo.InvariantCulture),
                };
                services.GetRequiredService<ITelemetry>().Event(TelemetryEvents.ExeStart, startup);

                var mainViewModel = services.GetRequiredService<MainViewModel>();
                var mainWindow = new MainWindow
                {
                    DataContext = mainViewModel,
                };
                desktop.MainWindow = mainWindow;
                _ = new LauncherGamepadInput(mainWindow);
                _mainViewModelActivation = mainViewModel.Activator.Activate();

                var localization = services.GetRequiredService<ILocalizationService>();
                var dialogs = services.GetRequiredService<IDialogService>();
                var actions = services.GetRequiredService<GameActionService>();
                var preDownload = services.GetRequiredService<PreDownloadService>();
                var aumid = ShellWindowIdentity.BuildAppUserModelId(Program.Bootstrap);
                _trayLifecycle = new TrayLifecycleService(
                    desktop,
                    mainWindow,
                    settings,
                    localization,
                    Program.Guard,
                    selection,
                    catalog,
                    services.GetRequiredService<INavigationService>(),
                    dialogs,
                    actions,
                    preDownload,
                    aumid,
                    WindowsLauncherLinks.ExecutablePath);

                var account = services.GetRequiredService<IAccountService>();
                var toasts = services.GetRequiredService<IToastService>();
                var registry = services.GetRequiredService<IGameRegistry>();
                var gameProcesses = services.GetRequiredService<IGameProcessLauncher>();
                var nativeIcons = services.GetRequiredService<INativeGameIconService>();
                var launcherShortcuts = services.GetRequiredService<LauncherShortcutService>();
                var videoDegradation = services.GetRequiredService<IVideoDegradationPolicyService>();
                var perfMonitor = services.GetRequiredService<IProcessPerformanceMonitor>();
                var actionRequests = actions.Requests
                    .Merge(preDownload.Requests)
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Subscribe(request =>
                    {
                        if (selection.CurrentGame?.AppCode != request.AppCode || !mainWindow.IsActive) return;
                        switch (request.Kind)
                        {
                            case GameActionRequestKind.SignIn:
                                dialogs.Show(new DialogRequest.Login());
                                break;
                            case GameActionRequestKind.Notice when request.MessageKey is { } notice:
                                toasts.Show(localization[notice], ToastKind.Success);
                                break;
                            case GameActionRequestKind.Warning when request.MessageKey is { } warning:
                                toasts.Show(localization[warning], ToastKind.Warning);
                                break;
                            case GameActionRequestKind.LaunchBlocked when request.Message is { } blocked &&
                                    request.InstallPath is { Length: > 0 } installPath:
                                _ = ShowLaunchDiskSpaceAsync(blocked, installPath);
                                break;
                            case GameActionRequestKind.Error:
                                var key = request.MessageKey ?? "error.unknown";
                                var message = localization[key];
                                toasts.Show(message == key ? localization["error.unknown"] : message, ToastKind.Error);
                                break;
                        }
                    });

                async Task ShowLaunchDiskSpaceAsync(string message, string installPath)
                {
                    if (!await dialogs.ConfirmAsync(localization["modal.system_prompt"], message,
                            localization["game.go_clean"], localization["game.later"])) return;

                    var volume = new DirectoryInfo(DiskSpace.VolumeOf(installPath));
                    if (volume.Exists)
                        await mainWindow.Launcher.LaunchDirectoryInfoAsync(volume);
                }

                var refreshLifetime = new CancellationTokenSource();
                var refreshToken = refreshLifetime.Token;
                var refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
                var processTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                var lastRefresh = DateTimeOffset.MinValue;
                var refreshTask = Task.CompletedTask;
                var processScan = Task.CompletedTask;
                var expiryNoticePending = false;
                var degradationNoticePending = false;
                AccountRestriction? pendingRestriction = null;

                async Task ReconcileNativeIconsAsync(bool scheduleTaskbarRefresh = false)
                {
                    try
                    {
                        var result = await launcherShortcuts.ReconcileOwnedShortcutsAsync(refreshToken);
                        // 对应 0x1403AD690 / 0x1401C61F0：仅合作单游戏渠道按首款游戏更新主窗和托盘图标，
                        // 并在快捷方式图标同步后触发 200ms 任务栏 AUMID 脱离/恢复。
                        if (NativeGameIconService.ShouldAppIconFollowGame(Program.Bootstrap.Channel))
                        {
                            var fallbacks = await launcherShortcuts.GetFallbackIconPathsAsync(refreshToken);
                            string? primaryFallback = null;
                            if (HyperSDK.Games.KnownGames.All.Count > 0)
                                fallbacks.TryGetValue(HyperSDK.Games.KnownGames.All[0].AppCode, out primaryFallback);
                            _trayLifecycle?.ApplyAppIcon(nativeIcons.GetEffectiveAppIconPath(primaryFallback));
                            if (scheduleTaskbarRefresh || result.Updated > 0)
                                _trayLifecycle?.ScheduleTaskbarIconRefresh();
                        }
                    }
                    catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { }
                }

                async Task RefreshNativeIconsAsync(bool reconcileEvenIfUnchanged = false, bool repairPinnedTaskbar = false)
                {
                    try
                    {
                        if (repairPinnedTaskbar)
                            _ = await launcherShortcuts.RepairPinnedTaskbarShortcutsAsync(refreshToken);

                        var fallbacks = await launcherShortcuts.GetFallbackIconPathsAsync(refreshToken);
                        var changed = await nativeIcons.RefreshAsync(fallbacks, refreshToken);
                        if (changed || reconcileEvenIfUnchanged)
                            await ReconcileNativeIconsAsync(scheduleTaskbarRefresh: changed);
                    }
                    catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { }
                }

                var initialNativeIconSync = true;
                async Task RefreshGameStatusAsync()
                {
                    try
                    {
                        // 官方启动器可能在 HyperLauncher 打开期间更新同一份游戏。
                        if (!actions.IsBusy && !preDownload.IsBusy)
                            await registry.RefreshAsync(refreshToken);

                        var initialSync = initialNativeIconSync;
                        initialNativeIconSync = false;
                        await Task.WhenAll(
                            catalog.RefreshAsync(refreshToken),
                            actions.RefreshAsync(cancellationToken: refreshToken),
                            preDownload.RefreshAsync(cancellationToken: refreshToken),
                            RefreshNativeIconsAsync(reconcileEvenIfUnchanged: initialSync, repairPinnedTaskbar: initialSync));
                    }
                    catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { }
                }

                void RefreshGameStatus()
                {
                    var now = DateTimeOffset.UtcNow;
                    if (!refreshTask.IsCompleted || now - lastRefresh < TimeSpan.FromSeconds(30)) return;
                    lastRefresh = now;
                    refreshTask = RefreshGameStatusAsync();
                }


                async Task ScanGameProcessesAsync()
                {
                    try { await gameProcesses.ScanInstalledProcessesAsync(registry.Current, refreshToken); }
                    catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { }
                }

                void ScanGameProcesses()
                {
                    if (processScan.IsCompleted) processScan = ScanGameProcessesAsync();
                }

                async Task InitializeGameProcessesAsync()
                {
                    try
                    {
                        await gameProcesses.ReattachAsync(refreshToken);
                        ScanGameProcesses();
                    }
                    catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { }
                }

                void ShowSessionNotice()
                {
                    if (!mainWindow.IsVisible || !mainWindow.IsActive ||
                        mainWindow.WindowState == WindowState.Minimized) return;

                    var restriction = pendingRestriction;
                    pendingRestriction = null;
                    var expired = expiryNoticePending;
                    expiryNoticePending = false;
                    if (account.CurrentUser is not null) return;

                    if (restriction is not null)
                        dialogs.Show(new DialogRequest.AccountRestricted(restriction));
                    else if (expired)
                        toasts.Show(localization["login.session_expired"], ToastKind.Warning);
                }

                void ShowDegradationNotice()
                {
                    if (!degradationNoticePending) return;
                    if (!mainWindow.IsVisible || !mainWindow.IsActive ||
                        mainWindow.WindowState == WindowState.Minimized) return;

                    degradationNoticePending = false;
                    toasts.Show(localization["dynamic_bg.system_resources_low"], ToastKind.Warning);
                }

                void OnActivated(object? sender, EventArgs args)
                {
                    ShowSessionNotice();
                    ShowDegradationNotice();
                    _ = account.ValidateSessionAsync();
                    RefreshGameStatus();
                    ScanGameProcesses();
                }

                mainWindow.Activated += OnActivated;
                var systemResume = new SystemResumeMonitor(mainWindow, () => OnActivated(mainWindow, EventArgs.Empty));
                var expirySubscription = account.SessionExpired.ObserveOn(AvaloniaScheduler.Instance).Subscribe(_ =>
                {
                    expiryNoticePending = true;
                    ShowSessionNotice();
                });
                var restrictionSubscription = account.SessionRestricted.ObserveOn(AvaloniaScheduler.Instance).Subscribe(restriction =>
                {
                    pendingRestriction = restriction;
                    ShowSessionNotice();
                });
                var degradationSubscription = videoDegradation.Evaluated
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Subscribe(result =>
                    {
                        if (!result.FallbackTriggered) return;
                        degradationNoticePending = true;
                        ShowDegradationNotice();
                    });
                var perfRunningSubscription = gameProcesses.Running.Subscribe(running =>
                {
                    foreach (var code in running)
                    {
                        if (gameProcesses.TryGetProcessId(code, out var pid))
                        {
                            perfMonitor.TrackGameProcess(code, pid);
                            return;
                        }
                    }

                    perfMonitor.StopGameProcess();
                });
                var perfExitedSubscription = gameProcesses.Exited.Subscribe(code => perfMonitor.StopGameProcess(code));

                async Task EvaluateVideoDegradationAsync()
                {
                    try { await videoDegradation.EvaluateAsync(refreshToken); }
                    catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { }
                }

                // 这些任务互不依赖，不能串行阻塞首帧；各服务自行发布可恢复的初始状态。
                perfMonitor.StartLauncherMonitor(Program.Bootstrap.AppCode);
                _ = EvaluateVideoDegradationAsync();
                _ = account.RestoreAsync();

                _ = InitializeGameProcessesAsync();
                RefreshGameStatus();
                refreshTimer.Tick += (_, _) => RefreshGameStatus();
                refreshTimer.Start();
                processTimer.Tick += (_, _) => ScanGameProcesses();
                processTimer.Start();
                var mcp = services.GetRequiredService<GuiMcpServer>();
                var mcpSubscription = settings.LauncherChanged
                    .Select(value => (value.McpEnabled, value.McpPort, value.McpToken))
                    .DistinctUntilChanged()
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Subscribe(_ => mcp.ApplySettings());
                var publisherIconSubscription = settings.LauncherChanged
                    .Select(value => value.Publisher)
                    .DistinctUntilChanged()
                    .Skip(1)
                    .Subscribe(publisher =>
                    {
                        _ = publisher;
                        _ = RefreshNativeIconsAsync(reconcileEvenIfUnchanged: true);
                        _ = EvaluateVideoDegradationAsync();
                    });

                desktop.Exit += (_, _) =>
                {
                    mainWindow.Activated -= OnActivated;
                    systemResume.Dispose();
                    refreshTimer.Stop();
                    processTimer.Stop();
                    refreshLifetime.Cancel();
                    refreshLifetime.Dispose();
                    expirySubscription.Dispose();
                    restrictionSubscription.Dispose();
                    degradationSubscription.Dispose();
                    perfRunningSubscription.Dispose();
                    perfExitedSubscription.Dispose();
                    actionRequests.Dispose();
                    mcpSubscription.Dispose();
                    publisherIconSubscription.Dispose();
                    mcp.Dispose();
                    _trayLifecycle?.Dispose();
                    _trayLifecycle = null;
                    _mainViewModelActivation?.Dispose();
                    _mainViewModelActivation = null;
                    AppHost.Shutdown();
                };
            }

            base.OnFrameworkInitializationCompleted();
        }

        private static void ReconcileRunAtLoginRegistration(
            IServiceProvider services,
            LauncherSettings settings)
        {
            try
            {
                // 以持久设置为准，清理残留项或刷新移动后的可执行文件路径。
                services.GetRequiredService<IRunAtLoginService>().SetEnabled(settings.RunAtLogin);
            }
            catch
            {
                // 注册服务已记录具体错误，失败不能阻断启动器进入主界面。
            }
        }
    }
}
