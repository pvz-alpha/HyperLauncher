using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Platform;

namespace HyperLauncher.Services.Shell;

/// <summary>
/// 管理主窗口关闭、托盘恢复和显式退出之间的生命周期边界。
/// </summary>
internal sealed class TrayLifecycleService : IDisposable
{
    private static readonly Uri TrayIconUri =
        new("avares://HyperLauncher/Assets/Brand/app.ico");

    private static readonly TimeSpan TaskbarRefreshRestoreDelay = TimeSpan.FromMilliseconds(200);

    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly MainWindow _window;
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogs;
    private readonly GameActionService _actions;
    private readonly PreDownloadService _preDownload;
    private readonly string _appUserModelId;
    private readonly string? _launcherExecutablePath;
    private readonly NativeMenuItem _showWindowItem;
    private readonly NativeMenuItem _exitItem;
    private readonly TrayIcon _trayIcon;
    private readonly IDisposable? _activationSubscription;
    private readonly IDisposable _languageSubscription;

    private IDisposable? _taskbarRestoreTimer;
    private string? _appliedAppIconPath;
    private long _lastTrayClickTimestamp;
    private bool _exitRequested;
    private bool _confirmingExit;
    private bool _disposed;

    public TrayLifecycleService(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window,
        ISettingsService settings,
        ILocalizationService localization,
        ISingleInstanceGuard? singleInstanceGuard,
        IGameSelectionService selection,
        IGameCatalogService catalog,
        INavigationService navigation,
        IDialogService dialogs,
        GameActionService actions,
        PreDownloadService preDownload,
        string appUserModelId,
        string? launcherExecutablePath)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);

        _desktop = desktop;
        _window = window;
        _settings = settings;
        _localization = localization;
        _dialogs = dialogs;
        _actions = actions;
        _preDownload = preDownload;
        _appUserModelId = appUserModelId;
        _launcherExecutablePath = launcherExecutablePath;

        _showWindowItem = new NativeMenuItem();
        _exitItem = new NativeMenuItem();

        var menu = new NativeMenu
        {
            _showWindowItem,
            new NativeMenuItemSeparator(),
            _exitItem
        };

        using var iconStream = AssetLoader.Open(TrayIconUri);
        _trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "HyperLauncher",
            Menu = menu,
            IsVisible = true,
        };

        UpdateMenuText();

        _window.Opened += OnWindowOpened;
        _window.Closing += OnWindowClosing;
        _window.Closed += OnWindowClosed;
        _showWindowItem.Click += OnShowWindowClicked;
        _exitItem.Click += OnExitClicked;
        _trayIcon.Clicked += OnTrayIconClicked;

        ApplyWindowShellIdentity();

        _languageSubscription = _localization.LanguageChanged
            .Skip(1)
            .Subscribe(_ => RunOnUiThread(UpdateMenuText));

        _activationSubscription = singleInstanceGuard?.ActivationRequested
            .Subscribe(target => RunOnUiThread(() =>
            {
                if (catalog.Find(target) is { } game)
                {
                    _ = selection.SelectAsync(game.AppCode);
                    navigation.NavigateTo(AppPage.GameHome);
                }
                ShowMainWindow();
            }));
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_exitRequested || e.CloseReason != WindowCloseReason.WindowClosing)
        {
            return;
        }

        if (_confirmingExit)
        {
            e.Cancel = true;
            return;
        }

        if (_settings.Launcher.CloseToTray)
        {
            e.Cancel = true;
            _lastTrayClickTimestamp = 0;
            _window.HideToTray();
            return;
        }

        if (_settings.Launcher.CloseToTrayPreference is null || InterruptedOnExit is not null)
        {
            e.Cancel = true;
            _ = RequestExitAsync(fromCloseButton: true);
        }
    }

    private void OnShowWindowClicked(object? sender, EventArgs e) => ShowMainWindow();

    private void OnExitClicked(object? sender, EventArgs e) => _ = RequestExitAsync();

    private async Task RequestExitAsync(bool fromCloseButton = false)
    {
        if (_disposed || _exitRequested || _confirmingExit) return;

        _confirmingExit = true;
        try
        {
            if (fromCloseButton && _settings.Launcher.CloseToTrayPreference is null)
            {
                var choice = new CloseBehaviourDetail(_localization["dialog.firstexit.minimize_system_tray"],
                    _localization["dialog.firstexit.exit_app"]);
                if (!await _dialogs.ConfirmAsync(new ConfirmRequest(_localization["dialog.firstexit.prompt"],
                        _localization["dialog.firstexit.clicked_close_button_want"],
                        _localization["dialog.firstexit.ok"], Detail: choice, ShowCancel: false))) return;

                await _settings.UpdateLauncherAsync(settings => settings with { CloseToTray = choice.Minimize });
                if (choice.Minimize)
                {
                    _lastTrayClickTimestamp = 0;
                    _window.HideToTray();
                    return;
                }
            }

            if (InterruptedOnExit is { } phase)
            {
                ShowMainWindow();
                var key = phase is DownloadPhase.GameCompleteCheck
                    ? "common.game_complete_checking_do_want_exit_app"
                    : "common.game_installing_do_want_exit_app";
                if (!await _dialogs.ConfirmAsync(_localization["common.prompt"], _localization[key],
                    _localization["common.ok"], _localization["modal.cancel"])) return;
            }
        }
        finally
        {
            _confirmingExit = false;
        }

        _exitRequested = true;
        if (!_desktop.TryShutdown())
        {
            _exitRequested = false;
        }
    }

    private DownloadPhase? InterruptedOnExit => _actions.InterruptedOnExit ??
        (_preDownload.IsCheckingArchives ? DownloadPhase.Check : null);

    private void OnTrayIconClicked(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = _lastTrayClickTimestamp;
        _lastTrayClickTimestamp = now;

        if (previous == 0)
        {
            return;
        }

        var maximumInterval = Application.Current?.PlatformSettings?
            .GetDoubleTapTime(PointerType.Mouse) ?? TimeSpan.FromMilliseconds(500);

        if (Stopwatch.GetElapsedTime(previous, now) > maximumInterval)
        {
            return;
        }

        _lastTrayClickTimestamp = 0;
        ShowMainWindow();
    }

    internal void ApplyAppIcon(string? iconPath) => RunOnUiThread(() =>
    {
        if (_disposed) return;
        _appliedAppIconPath = iconPath;
        try
        {
            WindowIcon icon;
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
            {
                using var stream = File.OpenRead(iconPath);
                icon = new WindowIcon(stream);
            }
            else
            {
                using var fallback = AssetLoader.Open(TrayIconUri);
                icon = new WindowIcon(fallback);
            }

            _window.Icon = icon;
            _trayIcon.Icon = icon;
        }
        catch (Exception)
        {
            // 图标读取失败时保留当前窗口与托盘图标。
        }

        ApplyWindowShellIdentity();
    });

    /// <summary>
    /// 对应官方 0x1401C61F0 -> 0x1401C64B0：合作渠道图标更新并完成 Shell 快捷方式同步后，
    /// 临时将主窗口 AUMID 切至 .IconRefresh 并在 200ms 后恢复，促使任务栏重绘分组图标。
    /// </summary>
    internal void ScheduleTaskbarIconRefresh() => RunOnUiThread(() =>
    {
        if (_disposed || string.IsNullOrWhiteSpace(_appUserModelId)) return;
        var hwnd = _window.TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0) return;

        _taskbarRestoreTimer?.Dispose();
        _taskbarRestoreTimer = null;

        if (!ShellWindowIdentity.TryDetachTaskbarGroup(hwnd, _appUserModelId))
            return;

        _taskbarRestoreTimer = DispatcherTimer.RunOnce(() =>
        {
            _taskbarRestoreTimer = null;
            if (_disposed) return;
            var currentHwnd = _window.TryGetPlatformHandle()?.Handle ?? 0;
            if (currentHwnd != 0)
                _ = ShellWindowIdentity.TryRestoreTaskbarGroup(currentHwnd, _appUserModelId);
        }, TaskbarRefreshRestoreDelay);
    });

    private void OnWindowOpened(object? sender, EventArgs e) => ApplyWindowShellIdentity();

    private void OnWindowClosed(object? sender, EventArgs e) => ClearWindowShellIdentity();

    private void ApplyWindowShellIdentity()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_appUserModelId) || string.IsNullOrWhiteSpace(_launcherExecutablePath))
            return;
        var hwnd = _window.TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0) return;

        _ = ShellWindowIdentity.TryApplyWindowProperties(
            hwnd, _appUserModelId, _launcherExecutablePath, _window.Title ?? "HyperLauncher", _appliedAppIconPath);
    }

    private void ClearWindowShellIdentity()
    {
        _taskbarRestoreTimer?.Dispose();
        _taskbarRestoreTimer = null;

        var hwnd = _window.TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd != 0)
            _ = ShellWindowIdentity.TryClearWindowProperties(hwnd);
    }

    private void ShowMainWindow()
    {
        if (_disposed)
        {
            return;
        }

        _window.ShowAndActivate();
    }

    private void UpdateMenuText()
    {
        if (_disposed)
        {
            return;
        }

        _showWindowItem.Header = _localization["tray.show_mainwnd"];
        _exitItem.Header = _localization["tray.exit"];
    }

    private void RunOnUiThread(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                action();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearWindowShellIdentity();

        _activationSubscription?.Dispose();
        _languageSubscription.Dispose();

        _window.Opened -= OnWindowOpened;
        _window.Closing -= OnWindowClosing;
        _window.Closed -= OnWindowClosed;
        _showWindowItem.Click -= OnShowWindowClicked;
        _exitItem.Click -= OnExitClicked;
        _trayIcon.Clicked -= OnTrayIconClicked;

        _trayIcon.IsVisible = false;
        _trayIcon.Dispose();
    }
}
