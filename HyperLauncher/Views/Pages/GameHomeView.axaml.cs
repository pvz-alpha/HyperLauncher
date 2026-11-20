using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Windows.Input;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Composition;
using HyperLauncher.Controls;
using HyperLauncher.ViewModels;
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

    private bool IsPageVisible => IsPageActive && IsEffectivelyVisible &&
                                  _window is { IsVisible: true, WindowState: not WindowState.Minimized };

    private void OnWindowActivated(object? sender, EventArgs e) =>
        RequestRefresh(refreshSurvey: false, refreshDashboard: true);

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdatePageVisibility();
    }

    private void UpdatePageVisibility() => _model.Dashboard.IsPageVisible = IsPageVisible;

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

        if (Motion.IsReduced(_model.IsMotionReduced))
        {
            player.CloseDelay = TimeSpan.Zero;
            SetVideoOpacityWithoutTransition(player, 0);
            return;
        }

        // 用户切到静态壁纸时官方视频按 800ms 淡出，与热点交叉淡化同步；
        // 游戏切换仍按 300ms 退场，不拖慢新游戏内容入场。
        var duration = _model.IsDynamicWallpaper ? VideoFadeOutDuration : WallpaperSwitchFadeDuration;
        player.CloseDelay = duration;
        SetVideoTransition(player, duration);
        player.Opacity = 0;
    }

    private void OnBackgroundVideoFirstFramePresented(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_model.ShowDynamicWallpaper ||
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

    private void OnMainActionPointerEntered(object? sender, PointerEventArgs e) =>
        SetMainDownloadHover(true);

    private void OnMainActionPointerExited(object? sender, PointerEventArgs e) => SetMainDownloadHover(false);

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
        PreDownloadProgressCard.DataContext = _model.Action.PreDownloadButton.Card;
        UpdateProgressPopup(PreDownloadProgressPopup, hovered, _model.Action.PreDownloadButton.Card);
        UpdatePersistentTip();
    }

    // Popup 是独立顶层窗口，按钮隐藏或切换游戏时必须显式关闭，不能依赖父级可见性。
    private void UpdatePersistentTip()
    {
        var button = _model.Action.PreDownloadButton;
        PreDownloadPersistentTip.PlacementTarget = PreDownloadButton;
        PreDownloadPersistentTip.DataContext = _model;
        PreDownloadPersistentTip.IsOpen = button.IsVisible && button.HasPersistentTip &&
                                          !_preDownloadHovered && IsPageVisible;
    }

    private void OnProgressCardChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshDownloadPopups, DispatcherPriority.Render);

    private void RefreshDownloadPopups()
    {
        if (!IsPageVisible) return;

        MainDownloadProgressCard.DataContext = _model.Action.MainDownloadCard;
        PreDownloadProgressCard.DataContext = _model.Action.PreDownloadButton.Card;
        UpdateProgressPopup(MainDownloadProgressPopup, _mainActionHovered, _model.Action.MainDownloadCard);
        UpdateProgressPopup(PreDownloadProgressPopup, _preDownloadHovered, _model.Action.PreDownloadButton.Card);
        UpdatePersistentTip();
    }

    private void CloseDownloadPopups()
    {
        MainDownloadProgressPopup.IsOpen = false;
        PreDownloadProgressPopup.IsOpen = false;
        PreDownloadPersistentTip.IsOpen = false;
    }

    private static void UpdateProgressPopup(Popup popup, bool hovered, DownloadCardModel card) =>
        popup.IsOpen = hovered && card.IsActive;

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
