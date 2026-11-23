using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Services;

/// <summary>
/// 管理主窗口关闭、托盘恢复和显式退出之间的生命周期边界。
/// </summary>
internal sealed class TrayLifecycleService : IDisposable
{
    private static readonly Uri TrayIconUri =
        new("avares://HyperLauncher/Assets/Brand/app.ico");

    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly MainWindow _window;
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogs;
    private readonly GameActionService _actions;
    private readonly NativeMenuItem _showWindowItem;
    private readonly NativeMenuItem _exitItem;
    private readonly TrayIcon _trayIcon;
    private readonly IDisposable? _activationSubscription;
    private readonly IDisposable _languageSubscription;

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
        GameActionService actions)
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

        _window.Closing += OnWindowClosing;
        _showWindowItem.Click += OnShowWindowClicked;
        _exitItem.Click += OnExitClicked;
        _trayIcon.Clicked += OnTrayIconClicked;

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

        if (_settings.Launcher.CloseToTray)
        {
            e.Cancel = true;
            _lastTrayClickTimestamp = 0;
            _window.HideToTray();
            return;
        }

        if (_actions.InterruptedOnExit is not null)
        {
            e.Cancel = true;
            _ = RequestExitAsync();
        }
    }

    private void OnShowWindowClicked(object? sender, EventArgs e) => ShowMainWindow();

    private void OnExitClicked(object? sender, EventArgs e) => _ = RequestExitAsync();

    private async Task RequestExitAsync()
    {
        if (_disposed || _exitRequested || _confirmingExit) return;

        if (_actions.InterruptedOnExit is { } phase)
        {
            _confirmingExit = true;
            ShowMainWindow();
            try
            {
                var key = phase is DownloadPhase.GameCompleteCheck or DownloadPhase.Download or DownloadPhase.Check
                    ? "common.game_complete_checking_do_want_exit_app"
                    : "common.game_installing_do_want_exit_app";
                if (!await _dialogs.ConfirmAsync(_localization["common.prompt"], _localization[key],
                    _localization["common.ok"], _localization["modal.cancel"])) return;
            }
            finally
            {
                _confirmingExit = false;
            }
        }

        _exitRequested = true;
        if (!_desktop.TryShutdown())
        {
            _exitRequested = false;
        }
    }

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

        _activationSubscription?.Dispose();
        _languageSubscription.Dispose();

        _window.Closing -= OnWindowClosing;
        _showWindowItem.Click -= OnShowWindowClicked;
        _exitItem.Click -= OnExitClicked;
        _trayIcon.Clicked -= OnTrayIconClicked;

        _trayIcon.IsVisible = false;
        _trayIcon.Dispose();
    }
}
