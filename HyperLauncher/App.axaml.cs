using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperLauncher.ViewModels;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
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

                var mainViewModel = services.GetRequiredService<MainViewModel>();
                var mainWindow = new MainWindow
                {
                    DataContext = mainViewModel,
                };
                desktop.MainWindow = mainWindow;
                _mainViewModelActivation = mainViewModel.Activator.Activate();

                var localization = services.GetRequiredService<ILocalizationService>();
                _trayLifecycle = new TrayLifecycleService(
                    desktop,
                    mainWindow,
                    settings,
                    localization,
                    Program.Guard);

                var account = services.GetRequiredService<IAccountService>();
                var toasts = services.GetRequiredService<IToastService>();
                var expiryNoticePending = false;

                void ShowExpiryNotice()
                {
                    if (!expiryNoticePending || !mainWindow.IsVisible || !mainWindow.IsActive ||
                        mainWindow.WindowState == WindowState.Minimized) return;

                    expiryNoticePending = false;
                    if (account.CurrentUser is null)
                        toasts.Show(localization["login.session_expired"], ToastKind.Warning, TimeSpan.FromSeconds(6));
                }

                void OnActivated(object? sender, EventArgs args)
                {
                    ShowExpiryNotice();
                    _ = account.ValidateSessionAsync();
                }

                mainWindow.Activated += OnActivated;
                var expirySubscription = account.SessionExpired.ObserveOn(AvaloniaScheduler.Instance).Subscribe(_ =>
                {
                    expiryNoticePending = true;
                    ShowExpiryNotice();
                });

                // 这些任务互不依赖，不能串行阻塞首帧；各服务自行发布可恢复的初始状态。
                _ = account.RestoreAsync();

                _ = services.GetRequiredService<IGameRegistry>().RefreshAsync();
                _ = services.GetRequiredService<IGameCatalogService>().RefreshAsync();
                _ = services.GetRequiredService<IPreDownloadService>().RefreshAsync();

                desktop.ShutdownRequested += (_, _) =>
                {
                    mainWindow.Activated -= OnActivated;
                    expirySubscription.Dispose();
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
