using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Windows.Input;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Controls.Home;
using HyperLauncher.Controls.Overlays;
using HyperLauncher.Controls.Rendering;
using HyperLauncher.Presentation;
using HyperLauncher.ViewModels.Home;
using HyperLauncher.ViewModels.Shell;
using HyperLauncher.Composition;
using HyperLauncher.Views.Panels;

namespace HyperLauncher.Views.Pages;

/// <summary>
/// 游戏主页的视图协调器：只处理视觉树生命周期、视频淡入淡出和悬停浮窗，业务状态由 <see cref="GameHomeViewModel"/> 提供。
/// </summary>
public partial class GameHomeView : UserControl
{
    private static readonly TimeSpan ResizeSettle = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan VideoFadeInDuration = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan VideoFadeOutDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan WallpaperSwitchFadeDuration = TimeSpan.FromMilliseconds(800);

    public static readonly StyledProperty<bool> IsPageActiveProperty =
        AvaloniaProperty.Register<GameHomeView, bool>(nameof(IsPageActive), defaultValue: true);

    public static readonly StyledProperty<bool> IsPageImmersedProperty =
        AvaloniaProperty.Register<GameHomeView, bool>(nameof(IsPageImmersed));

    private readonly GameHomeViewModel _model;
    private readonly Control _footerArea;
    private readonly Control _hotspotArea;
    private readonly MediaRail _mediaRailArea;

    private IDisposable? _layoutWatch;
    private readonly DispatcherTimer _contentRefreshTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private Window? _window;
    private string? _openedVideoSource;
    private int _presentationGeneration;
    private int _videoSessionGeneration;
    private bool _mainActionHovered;
    private bool _preDownloadHovered;

    public GameHomeView()
    {
        InitializeComponent();

        _footerArea = FooterArea;
        _hotspotArea = HotspotArea;
        _mediaRailArea = MediaRailArea;
        _model = AppHost.Get<GameHomeViewModel>();
        Root.DataContext = _model;
        MainActionButton.ActionHoverChanged += OnMainActionHoverChanged;
    }

    public bool IsPageActive
    {
        get => GetValue(IsPageActiveProperty);
        set => SetValue(IsPageActiveProperty, value);
    }

    public bool IsPageImmersed
    {
        get => GetValue(IsPageImmersedProperty);
        set => SetValue(IsPageImmersedProperty, value);
    }

    private void OnWallpaperFocusChanged(object? sender, FocusChangedEventArgs e) =>
        WallpaperControls.Classes.Set("keyboard-focus", e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional
            && e.NewFocusedElement is Visual focused && WallpaperControls.IsVisualAncestorOf(focused));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Popup 脱离主视觉树后不再依赖 namescope/DataContext 绑定，避免打开浮窗时产生绑定警告。
        PreDownloadProgressPopup.PlacementTarget = PreDownloadButton;
        MainDownloadProgressPopup.PlacementTarget = MainActionButton;
        PreDownloadProgressCard.DataContext = _model.Action.PreDownloadButton.Card;
        MainDownloadProgressCard.DataContext = _model.Action.MainDownloadCard;

        var topLevel = TopLevel.GetTopLevel(this);
        _layoutWatch = this.GetObservable(BoundsProperty)
            .Select(static bounds => bounds.Width)
            .DistinctUntilChanged()
            .Throttle(ResizeSettle, AvaloniaScheduler.Instance)
            .Subscribe(width => _model.DisplayWidth = width);

        _model.PresentationChanging += OnPresentationChanging;
        _model.PresentationPrepared += OnPresentationPrepared;
        _model.Action.ProgressCardChanged += OnProgressCardChanged;
        _window = topLevel as Window;
        if (_window is not null)
        {
            _window.Activated += OnWindowActivated;
            _window.PropertyChanged += OnWindowPropertyChanged;
        }
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _contentRefreshTimer.Tick += OnContentRefreshTick;
        _contentRefreshTimer.Start();
        _model.Activator.Activate();
        ApplyImmersion(animate: false);
        UpdatePageVisibility();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseDownloadPopups();
        Interlocked.Increment(ref _presentationGeneration);
        Interlocked.Increment(ref _videoSessionGeneration);
        _openedVideoSource = null;
        _layoutWatch?.Dispose();
        _layoutWatch = null;
        _model.PresentationChanging -= OnPresentationChanging;
        _model.PresentationPrepared -= OnPresentationPrepared;
        _model.Action.ProgressCardChanged -= OnProgressCardChanged;
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivated;
            _window.PropertyChanged -= OnWindowPropertyChanged;
            _window = null;
        }
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _contentRefreshTimer.Stop();
        _contentRefreshTimer.Tick -= OnContentRefreshTick;
        _model.Activator.Deactivate();

        base.OnDetachedFromVisualTree(e);
    }

    internal bool IsPageGestureSource(Visual source)
    {
        if (!IsPageActive) return false;

        for (Visual? visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual == this) return true;
            if (visual is Button or TextBox or ScrollViewer or MediaRail or DashboardPanel ||
                visual == HomeFeed && !IsPageImmersed) return false;
        }

        return false;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || e.Source is not Visual source || !IsPageGestureSource(source)) return;

        switch (e.GetCurrentPoint(this).Properties.PointerUpdateKind)
        {
            case PointerUpdateKind.LeftButtonPressed when e.ClickCount == 2 && DataContext is MainViewModel shell:
                ((ICommand)shell.ToggleImmersion).Execute(null);
                e.Handled = true;
                break;
            case PointerUpdateKind.RightButtonPressed:
                _model.CloseDashboard();
                e.Handled = true;
                break;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_window is null) return;

        if (change.Property == IsPageActiveProperty)
        {
            if (!IsPageActive)
            {
                CloseDownloadPopups();
                _mediaRailArea.CloseFlyouts();
            }
            else ApplyImmersion(animate: false);

            UpdatePageVisibility();
            RequestRefresh(refreshSurvey: false, refreshDashboard: true);
        }
        else if (change.Property == IsPageImmersedProperty)
        {
            ApplyImmersion(animate: IsPageActive && !Motion.IsReduced(_model.IsMotionReduced));
        }
    }

    private void ApplyImmersion(bool animate)
    {
        if (IsPageActive && IsPageImmersed) _model.CloseDashboard();
        _mediaRailArea.CloseFlyouts();
        if (!IsPageImmersed && animate)
            SetMotionState(HomeFeed, 0, 40, hidden: true, animate: false);
        SetMotionState(HomeFeed, 0, 20, IsPageImmersed, animate);
        SetMotionState(_hotspotArea, -20, 0, IsPageImmersed, animate);
        SetMotionState(_mediaRailArea, 20, 0, IsPageImmersed, animate);
    }

    private bool IsMainWindowShown => _window is { IsVisible: true, WindowState: not WindowState.Minimized };

    private bool IsPageVisible => IsPageActive && IsEffectivelyVisible && IsMainWindowShown;

    private void OnWindowActivated(object? sender, EventArgs e) =>
        RequestRefresh(refreshSurvey: false, refreshDashboard: true);

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdatePageVisibility();
    }

    private void UpdatePageVisibility()
    {
        var windowShown = IsMainWindowShown;
        _model.IsMainWindowShown = windowShown;
        if (!windowShown)
        {
            // 最小化或隐藏至托盘时立即释放视频解码，含正在进行中的退场淡出，避免后台滞留或陈旧首帧回调污染。
            Interlocked.Increment(ref _videoSessionGeneration);
            _openedVideoSource = null;
            SetVideoOpacityWithoutTransition(BackgroundVideo, 0);
            BackgroundVideo.StopImmediately();
        }

        var visible = IsPageVisible;
        _model.Dashboard.IsPageVisible = visible;
        if (!visible) CloseDownloadPopups();
    }

    private void OnContentRefreshTick(object? sender, EventArgs e) =>
        RequestRefresh(refreshSurvey: true, refreshDashboard: false);

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
            Dispatcher.UIThread.Post(() => RequestRefresh(refreshSurvey: true, refreshDashboard: true));
    }

    private async void RequestRefresh(bool refreshSurvey, bool refreshDashboard)
    {
        if (!IsPageVisible) return;
        if (refreshDashboard) _model.Dashboard.RefreshOnActivation();

        try
        {
            await _model.RefreshContentAsync(refreshSurvey);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[home] revalidation failed ({ex.GetType().Name}).");
        }
    }

    private void OnBackgroundVideoOpening(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        Interlocked.Increment(ref _videoSessionGeneration);
        _openedVideoSource = null;
        SetVideoTransition(player, VideoFadeInDuration);
        SetVideoOpacityWithoutTransition(player, 0);
    }

    private void OnBackgroundVideoOpened(object? sender, EventArgs e)
    {
        if (sender is FfmpegVideoSurface player) _openedVideoSource = player.Source;
    }

    private void OnBackgroundVideoClosing(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        Interlocked.Increment(ref _videoSessionGeneration);
        _openedVideoSource = null;

        if (!_model.IsMainWindowShown || !_model.IsDynamicBackgroundEnabled || Motion.IsReduced(_model.IsMotionReduced))
        {
            player.CloseDelay = TimeSpan.Zero;
            SetVideoOpacityWithoutTransition(player, 0);
            return;
        }

        // 用户在主页切到静态壁纸时按 800ms 淡出，与热点交叉淡化同步；
        // 游戏切换仍按 300ms 退场，不拖慢新游戏内容入场。
        var duration = _model.IsDynamicWallpaper ? VideoFadeOutDuration : WallpaperSwitchFadeDuration;
        player.CloseDelay = duration;
        SetVideoTransition(player, duration);
        player.Opacity = 0;
    }

    private void OnBackgroundVideoFirstFramePresented(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        var generation = Volatile.Read(ref _videoSessionGeneration);
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != Volatile.Read(ref _videoSessionGeneration) ||
                !_model.ShowDynamicWallpaper ||
                !VideoSourcesEqual(player.Source, _model.BackgroundVideoSource))
            {
                return;
            }

            if (_model.IsMotionReduced)
            {
                SetVideoOpacityWithoutTransition(player, 1);
                return;
            }

            SetVideoTransition(player, VideoFadeInDuration);
            player.Opacity = 1;
        });
    }

    private void OnBackgroundVideoFailed(object? sender, EventArgs e)
    {
        if (sender is FfmpegVideoSurface player)
            _model.TryRecoverFromCachedVideoFailure(player.Source);
    }

    private void OnBackgroundVideoEnded(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player || !_model.ShowDynamicWallpaper) return;
        if (!player.IsEnded) return;
        if (!VideoSourcesEqual(_openedVideoSource, _model.BackgroundVideoSource)) return;

        if (_model.TryUseCachedVideoAtLoopBoundary()) return;

        player.Play();
    }

    private static void SetVideoOpacityWithoutTransition(FfmpegVideoSurface player, double opacity)
    {
        var transitions = player.Transitions;
        player.Transitions = null;
        player.Opacity = opacity;
        player.Transitions = transitions;
    }

    private static void SetVideoTransition(FfmpegVideoSurface player, TimeSpan duration)
    {
        player.Transitions =
        [
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Easing = new SplineEasing(0.42, 0, 0.58, 1),
            },
        ];
    }

    private static bool VideoSourcesEqual(string? opened, string? current)
    {
        if (string.Equals(opened, current, StringComparison.Ordinal)) return true;
        if (string.IsNullOrWhiteSpace(opened) || string.IsNullOrWhiteSpace(current)) return false;

        if (!Uri.TryCreate(opened, UriKind.Absolute, out var openedUri) ||
            !Uri.TryCreate(current, UriKind.Absolute, out var currentUri))
        {
            return string.Equals(opened, current, StringComparison.OrdinalIgnoreCase);
        }

        if (openedUri.IsFile && currentUri.IsFile)
        {
            return string.Equals(
                openedUri.LocalPath,
                currentUri.LocalPath,
                StringComparison.OrdinalIgnoreCase);
        }

        return openedUri.Equals(currentUri);
    }

    private void OnPresentationChanging(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _presentationGeneration);
        CloseDownloadPopups();
        _mediaRailArea.CloseFlyouts();
        SetContentMotion(hidden: true, animate: false);
    }

    private void OnMainActionHoverChanged(object? sender, EventArgs e) =>
        SetMainDownloadHover(IsPageVisible && MainActionButton.IsActionHovered);

    private void OnPreDownloadPointerEntered(object? sender, PointerEventArgs e) => SetPreDownloadHover(true);

    private void OnPreDownloadPointerExited(object? sender, PointerEventArgs e) => SetPreDownloadHover(false);

    private void SetMainDownloadHover(bool hovered)
    {
        _mainActionHovered = hovered;
        MainDownloadProgressCard.DataContext = _model.Action.MainDownloadCard;
        UpdateProgressPopup(MainDownloadProgressPopup, hovered, _model.Action.MainDownloadCard);
    }

    private void SetPreDownloadHover(bool hovered)
    {
        _preDownloadHovered = hovered;
        UpdatePreDownloadPopups();
    }

    private void UpdatePreDownloadPopups()
    {
        var button = _model.Action.PreDownloadButton;
        var visible = button.IsVisible && IsPageVisible;
        var tip = _preDownloadHovered ? button.Tooltip : button.PersistentTip;
        HoverTip.SetText(PreDownloadButton, visible ? tip : null);
        PreDownloadProgressCard.DataContext = button.Card;
        UpdateProgressPopup(PreDownloadProgressPopup, visible && _preDownloadHovered, button.Card);
    }

    private void OnProgressCardChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshDownloadPopups, DispatcherPriority.Render);

    private void RefreshDownloadPopups()
    {
        if (!IsPageVisible) return;

        MainDownloadProgressCard.DataContext = _model.Action.MainDownloadCard;
        UpdateProgressPopup(MainDownloadProgressPopup, _mainActionHovered, _model.Action.MainDownloadCard);
        UpdatePreDownloadPopups();
    }

    private void CloseDownloadPopups()
    {
        _mainActionHovered = false;
        _preDownloadHovered = false;
        MainDownloadProgressPopup.Dismiss();
        PreDownloadProgressPopup.Dismiss();
        HoverTip.Dismiss(PreDownloadButton);
    }

    private static void UpdateProgressPopup(HoverPopup popup, bool hovered, DownloadCardModel card) =>
        popup.IsShown = hovered && card.IsActive;

    private void OnPresentationPrepared(object? sender, EventArgs e)
    {
        if (IsPageActive && IsPageImmersed) _model.CloseDashboard();
        var generation = Volatile.Read(ref _presentationGeneration);
        if (Motion.IsReduced(_model.IsMotionReduced))
        {
            SetContentMotion(hidden: false, animate: false);
            return;
        }

        // 下一渲染拍再提交目标值，确保绑定刷新前隐藏起点已经生效。
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != Volatile.Read(ref _presentationGeneration)) return;
            SetContentMotion(hidden: false, animate: true);
        }, DispatcherPriority.Render);
    }

    private void SetContentMotion(bool hidden, bool animate)
    {
        SetMotionState(_footerArea, 0, 20, hidden, animate);
        SetMotionState(_hotspotArea, IsPageImmersed ? -20 : 0, IsPageImmersed ? 0 : 20,
            hidden || IsPageImmersed, animate);
        SetMotionState(_mediaRailArea, 20, 0, hidden || IsPageImmersed, animate);
    }

    private static void SetMotionState(
        Control? target,
        double offsetX,
        double offsetY,
        bool hidden,
        bool animate)
    {
        if (target is null) return;

        var transitions = target.Transitions;
        if (!animate) target.Transitions = null;

        target.Opacity = hidden ? 0 : 1;
        target.IsHitTestVisible = !hidden;
        target.IsEnabled = !hidden;
        target.RenderTransform = hidden
            ? Translate(offsetX, offsetY)
            : TransformOperations.Identity;

        if (!animate) target.Transitions = transitions;
    }

    private static TransformOperations Translate(double x, double y)
    {
        var builder = TransformOperations.CreateBuilder(1);
        builder.AppendTranslate(x, y);
        return builder.Build();
    }
}
