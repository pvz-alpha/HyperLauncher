using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Composition;
using HyperLauncher.Controls.Overlays;
using HyperLauncher.Controls.Rendering;
using HyperLauncher.Presentation;
using HyperLauncher.ViewModels.Home;
using HyperSDK.Models;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HyperLauncher.Controls.Home;

/// <summary>公告列表视图，处理滚动边界、官方逐行淡出遮罩、省略标题悬停提示和页签指示线。</summary>
public partial class NoticePanel : UserControl
{
    private const double RowHeight = 30;
    private const double ViewportReferenceHeight = 90;
    private const double FadeLookahead = 20;
    private const double BottomTolerance = 1;
    // 官方基于 Qt5WebEngineCore 5.15 (web_event_factory.cpp: cDefaultQtScrollStep = 20f * wheelScrollLines)。
    // Windows 默认滚轮 3 行时每格滚动 60px，恰好等于 2 行公告 (2 * 30px)。
    private const double QtWebEngineLineStepPixels = 20;
    private const uint DefaultWheelScrollLines = 3;
    private static readonly TimeSpan SmoothScrollDuration = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan TruncatedTitleDwell = TimeSpan.FromMilliseconds(500);
    private static readonly CornerRadius RightRoundedCorners = new(0, 16, 16, 0);
    private static readonly CornerRadius FullRoundedCorners = new(16);

    public static readonly StyledProperty<GameTheme> AccentProperty =
        AvaloniaProperty.Register<NoticePanel, GameTheme>(nameof(Accent), defaultValue: GameTheme.Endfield);

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<NoticePanel, bool>(nameof(IsMotionReduced));

    public static readonly StyledProperty<bool> HasBannerProperty =
        AvaloniaProperty.Register<NoticePanel, bool>(nameof(HasBanner), defaultValue: true);

    private IDisposable? _activation;
    private NoticePanelViewModel? _observedViewModel;
    private IDisposable? _indicatorRetry;
    private IDisposable? _locateRetry;
    private IDisposable? _titleTooltipDwell;
    private TextBlock? _hoveredTitle;
    private ScrollViewer? _scrollViewer;
    private Button? _locatedRow;
    private IBrush? _rowFadeMask;
    private bool _attached;
    private bool _indicatorPositioned;
    private int _indicatorUpdateVersion;
    private int _locateUpdateVersion;
    private int _fadeStartIndex = -1;
    private bool _showRowFade;

    // 鼠标滚轮平滑滚动状态
    private bool _isSmoothScrolling;
    private double _lastAppliedSmoothY;
    private double _scrollAnimStartY;
    private double _scrollAnimTargetY;
    private long _scrollAnimStartTicks;
    private int _scrollAnimGeneration;

    public NoticePanel()
    {
        InitializeComponent();

        _rowFadeMask = Application.Current?.FindResource("HlListFadeMaskGradient") as IBrush;
        DataContext = AppHost.Get<NoticePanelViewModel>();
        UpdateAccentPseudoClasses(Accent);
        UpdateBackdropCorners();
    }

    public GameTheme Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    public bool HasBanner
    {
        get => GetValue(HasBannerProperty);
        set => SetValue(HasBannerProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AccentProperty) UpdateAccentPseudoClasses(Accent);
        else if (change.Property == IsMotionReducedProperty) QueueTabIndicatorUpdate();
        else if (change.Property == HasBannerProperty) UpdateBackdropCorners();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _scrollViewer = this.FindControl<ScrollViewer>("NoticeScroll");
        _scrollViewer?.AddHandler(PointerWheelChangedEvent, OnNoticeWheelChanged, RoutingStrategies.Tunnel);
        UpdateBackdropCorners();
        Activate();
        Dispatcher.UIThread.Post(UpdateRowFadeMasks, DispatcherPriority.Loaded);
        QueueTabIndicatorUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _scrollViewer?.RemoveHandler(PointerWheelChangedEvent, OnNoticeWheelChanged);
        _scrollViewer = null;
        CancelSmoothScroll();
        DismissTitleTooltip();
        Deactivate();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_attached) return;

        CancelSmoothScroll();
        DismissTitleTooltip();
        Deactivate();
        Activate();
        Dispatcher.UIThread.Post(UpdateRowFadeMasks, DispatcherPriority.Loaded);
    }

    private void Activate()
    {
        if (!_attached) return;
        if (DataContext is not NoticePanelViewModel vm) return;

        _activation = vm.Activator.Activate();
        _observedViewModel = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        _indicatorPositioned = false;
        QueueTabIndicatorUpdate();
        QueueLocateUpdate();
    }

    private void Deactivate()
    {
        _observedViewModel?.PropertyChanged -= OnViewModelPropertyChanged;
        _observedViewModel = null;

        _activation?.Dispose();
        _activation = null;
        _indicatorRetry?.Dispose();
        _indicatorRetry = null;
        _locateRetry?.Dispose();
        _locateRetry = null;
        Interlocked.Increment(ref _indicatorUpdateVersion);
        Interlocked.Increment(ref _locateUpdateVersion);
        ClearLocatedRow();
        _indicatorPositioned = false;
    }

    private void UpdateBackdropCorners()
    {
        if (this.FindControl<BackdropBlur>("PanelBackdrop") is { } backdrop)
            backdrop.CornerRadius = HasBanner ? RightRoundedCorners : FullRoundedCorners;
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var scroll = _scrollViewer ?? this.FindControl<ScrollViewer>("NoticeScroll");
        // ScrollChanged 在布局阶段异步触发；仅当偏移偏离本轮平滑滚动写入值时才视为用户拖动滚动条等外部改动。
        if (_isSmoothScrolling && scroll is not null && Math.Abs(scroll.Offset.Y - _lastAppliedSmoothY) > 1.0)
            CancelSmoothScroll();

        if (Math.Abs(e.OffsetDelta.Y) > 0.01)
            DismissTitleTooltip();

        UpdateRowFadeMasks();
    }

    private void OnNoticeWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_scrollViewer is not { } scroll) return;

        var maxScroll = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        if (maxScroll <= 0 || Math.Abs(e.Delta.Y) <= double.Epsilon) return;

        // 触控板小数增量交给原生滚动立即响应，允许停在任意中间位置；
        // 离散鼠标滚轮（整数格）按官方 QtWebEngine 步长（wheelScrollLines * 20px，默认 60px = 2 行）滚动。
        if (!IsDiscreteWheelTick(e.Delta.Y))
            return;

        e.Handled = true;
        DismissTitleTooltip();

        var stepPixels = GetWheelStepPixels(scroll.Viewport.Height);
        var baseY = _isSmoothScrolling ? _scrollAnimTargetY : scroll.Offset.Y;
        var nextY = Math.Clamp(baseY - e.Delta.Y * stepPixels, 0, maxScroll);
        if (Math.Abs(nextY - scroll.Offset.Y) < 0.5)
        {
            CancelSmoothScroll();
            return;
        }

        if (Motion.IsReduced(IsMotionReduced))
        {
            CancelSmoothScroll();
            scroll.Offset = new Vector(scroll.Offset.X, nextY);
            return;
        }

        _scrollAnimStartY = scroll.Offset.Y;
        _lastAppliedSmoothY = scroll.Offset.Y;
        _scrollAnimTargetY = nextY;
        _scrollAnimStartTicks = Stopwatch.GetTimestamp();
        _isSmoothScrolling = true;
        var generation = ++_scrollAnimGeneration;
        RequestSmoothScrollFrame(generation);
    }

    private static bool IsDiscreteWheelTick(double deltaY)
    {
        var abs = Math.Abs(deltaY);
        return abs >= 0.99 && Math.Abs(abs - Math.Round(abs)) < 0.01;
    }

    private static unsafe double GetWheelStepPixels(double viewportHeight)
    {
        uint lines = DefaultWheelScrollLines;
        if (OperatingSystem.IsWindows())
        {
            uint osLines = 0;
            if (PInvoke.SystemParametersInfo(SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETWHEELSCROLLLINES, 0, &osLines, 0))
            {
                if (osLines == uint.MaxValue)
                    return viewportHeight > 0 ? viewportHeight : ViewportReferenceHeight;
                if (osLines > 0)
                    lines = osLines;
            }
        }

        return lines * QtWebEngineLineStepPixels;
    }

    private void RequestSmoothScrollFrame(int generation)
    {
        if (!_attached || !_isSmoothScrolling || generation != _scrollAnimGeneration) return;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            CancelSmoothScroll();
            return;
        }

        topLevel.RequestAnimationFrame(_ => StepSmoothScroll(generation));
    }

    private void StepSmoothScroll(int generation)
    {
        if (!_attached || !_isSmoothScrolling || generation != _scrollAnimGeneration || _scrollViewer is not { } scroll)
            return;

        var maxScroll = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var targetY = Math.Clamp(_scrollAnimTargetY, 0, maxScroll);
        var elapsed = Stopwatch.GetElapsedTime(_scrollAnimStartTicks);
        var progress = Math.Clamp(elapsed.TotalMilliseconds / SmoothScrollDuration.TotalMilliseconds, 0, 1);
        // 三次缓出贴近 Chromium 滚轮平滑滚动手感。
        var eased = 1 - Math.Pow(1 - progress, 3);
        var currentY = progress >= 1 ? targetY : _scrollAnimStartY + (targetY - _scrollAnimStartY) * eased;
        var finished = progress >= 1 || Math.Abs(targetY - currentY) < 0.5;
        if (finished) currentY = targetY;

        _lastAppliedSmoothY = currentY;
        scroll.Offset = new Vector(scroll.Offset.X, currentY);

        if (finished)
        {
            _isSmoothScrolling = false;
            return;
        }

        RequestSmoothScrollFrame(generation);
    }

    private void CancelSmoothScroll()
    {
        _isSmoothScrolling = false;
        _scrollAnimGeneration++;
    }

    private void OnNoticeContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        ApplyRowFadeMask(e.Container, e.Index);
    }

    private void UpdateRowFadeMasks()
    {
        var scroll = _scrollViewer ?? this.FindControl<ScrollViewer>("NoticeScroll");
        var itemsControl = this.FindControl<ItemsControl>("NoticeItems");
        if (scroll is null || itemsControl is null || DataContext is not NoticePanelViewModel vm) return;

        var itemCount = vm.Items.Count;
        var scrollTop = scroll.Offset.Y;
        var clientHeight = scroll.Viewport.Height;
        var scrollHeight = scroll.Extent.Height;
        var isAtBottom = scrollHeight <= 0 || clientHeight <= 0 || scrollTop + clientHeight >= scrollHeight - BottomTolerance;

        _showRowFade = !isAtBottom;
        _fadeStartIndex = isAtBottom || itemCount == 0
            ? -1
            : Math.Min((int)Math.Floor((scrollTop + ViewportReferenceHeight + FadeLookahead) / RowHeight) - 1, itemCount - 1);

        for (var index = 0; index < itemCount; index++)
        {
            if (itemsControl.ContainerFromIndex(index) is { } container)
                ApplyRowFadeMask(container, index);
        }
    }

    private void ApplyRowFadeMask(Control container, int index)
    {
        var shouldFade = _showRowFade && _fadeStartIndex >= 0 && index >= _fadeStartIndex;
        container.OpacityMask = shouldFade ? _rowFadeMask : null;
    }

    private void OnTitlePointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not TextBlock title || e.Pointer.Type == PointerType.Touch) return;

        CancelTitleTooltipDwell();
        if (_hoveredTitle is { } previous && !ReferenceEquals(previous, title))
            HoverTip.SetText(previous, null);

        _hoveredTitle = title;
        _titleTooltipDwell = DispatcherTimer.RunOnce(() =>
        {
            _titleTooltipDwell = null;
            if (!_attached || !ReferenceEquals(_hoveredTitle, title) || !title.IsPointerOver) return;
            if (!IsTitleTruncated(title) || string.IsNullOrWhiteSpace(title.Text)) return;

            HoverTip.SetText(title, title.Text);
        }, TruncatedTitleDwell);
    }

    private void OnTitlePointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is not TextBlock title) return;

        if (ReferenceEquals(_hoveredTitle, title))
        {
            CancelTitleTooltipDwell();
            _hoveredTitle = null;
        }

        HoverTip.SetText(title, null);
    }

    private void CancelTitleTooltipDwell()
    {
        _titleTooltipDwell?.Dispose();
        _titleTooltipDwell = null;
    }

    private void DismissTitleTooltip()
    {
        CancelTitleTooltipDwell();
        if (_hoveredTitle is { } title)
        {
            HoverTip.Dismiss(title);
            _hoveredTitle = null;
        }
    }

    private static bool IsTitleTruncated(TextBlock title)
    {
        var lines = title.TextLayout.TextLines;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].HasCollapsed) return true;
        }

        return false;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NoticePanelViewModel.SelectedTab) or
            nameof(NoticePanelViewModel.ShowTabStrip))
        {
            DismissTitleTooltip();
            QueueTabIndicatorUpdate();
            Dispatcher.UIThread.Post(UpdateRowFadeMasks, DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(NoticePanelViewModel.Items))
        {
            DismissTitleTooltip();
            Dispatcher.UIThread.Post(UpdateRowFadeMasks, DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(NoticePanelViewModel.ContextGeneration))
        {
            CancelSmoothScroll();
            DismissTitleTooltip();
            if (_scrollViewer is { } scroll) scroll.Offset = default;
            _indicatorPositioned = false;
            QueueTabIndicatorUpdate();
            Dispatcher.UIThread.Post(UpdateRowFadeMasks, DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(NoticePanelViewModel.LocatedTarget))
        {
            QueueLocateUpdate();
        }
    }

    private void QueueLocateUpdate()
    {
        _locateRetry?.Dispose();
        _locateRetry = null;
        var version = Interlocked.Increment(ref _locateUpdateVersion);
        ClearLocatedRow();

        if (!_attached || DataContext is not NoticePanelViewModel { LocatedTarget: { } target }) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_attached && version == Volatile.Read(ref _locateUpdateVersion))
                ApplyLocatedRow(target, version, retryCount: 0);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyLocatedRow(NoticeLocationTarget target, int version, int retryCount)
    {
        if (DataContext is not NoticePanelViewModel vm || vm.LocatedTarget != target)
        {
            ClearLocatedRow();
            return;
        }

        var itemsControl = this.FindControl<ItemsControl>("NoticeItems");
        var scroll = _scrollViewer ?? this.FindControl<ScrollViewer>("NoticeScroll");
        if (itemsControl is null || scroll is null) return;

        var selectedTabIndex = vm.SelectedTab is null ? -1 : vm.Tabs.IndexOf(vm.SelectedTab);
        if (selectedTabIndex != target.TabIndex || (uint)target.ItemIndex >= (uint)vm.Items.Count)
        {
            ClearLocatedRow();
            return;
        }

        var row = itemsControl.ContainerFromIndex(target.ItemIndex) is { } container
            ? container as Button ?? container.GetVisualDescendants().OfType<Button>().FirstOrDefault()
            : null;

        // 切回主页或退出沉浸期间容器尚未完成布局，采用有界重试而不强制同步布局。
        if (!IsEffectivelyVisible || scroll.Viewport.Height <= 0 || row is null || row.Bounds.Height <= 0)
        {
            if (retryCount >= 25) return;

            _locateRetry?.Dispose();
            _locateRetry = DispatcherTimer.RunOnce(() =>
            {
                _locateRetry = null;
                if (_attached && version == Volatile.Read(ref _locateUpdateVersion))
                    ApplyLocatedRow(target, version, retryCount + 1);
            }, TimeSpan.FromMilliseconds(20));
            return;
        }

        ClearLocatedRow();
        row.Classes.Set("located", true);
        _locatedRow = row;
        CancelSmoothScroll();
        row.BringIntoView();
        Dispatcher.UIThread.Post(UpdateRowFadeMasks, DispatcherPriority.Render);
    }

    private void ClearLocatedRow()
    {
        _locatedRow?.Classes.Set("located", false);
        _locatedRow = null;
    }

    private void QueueTabIndicatorUpdate()
    {
        if (!_attached) return;

        _indicatorRetry?.Dispose();
        _indicatorRetry = null;
        var version = Interlocked.Increment(ref _indicatorUpdateVersion);
        Dispatcher.UIThread.Post(() =>
        {
            if (_attached && version == Volatile.Read(ref _indicatorUpdateVersion))
                UpdateTabIndicator(version, retryCount: 0);
        }, DispatcherPriority.Render);
    }

    private void UpdateTabIndicator(int version, int retryCount)
    {
        var tabs = this.FindControl<ItemsControl>("TabStrip");
        var host = this.FindControl<Panel>("TabStripHost");
        var indicator = this.FindControl<Border>("TabIndicator");
        if (tabs is null || host is null || indicator is null ||
            DataContext is not NoticePanelViewModel vm)
        {
            return;
        }

        var index = vm.SelectedTab is null ? -1 : vm.Tabs.IndexOf(vm.SelectedTab);
        if (index < 0 || !vm.ShowTabStrip)
        {
            SetIndicator(indicator, 0, 0, animate: false);
            _indicatorPositioned = false;
            return;
        }

        var label = tabs.ContainerFromIndex(index) is { } container
            ? container.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(static text => text.Name == "TabLabel")
            : null;
        if (label?.TranslatePoint(default, host) is not { } origin || label.Bounds.Width <= 0)
        {
            if (retryCount >= 8) return;

            _indicatorRetry?.Dispose();
            _indicatorRetry = DispatcherTimer.RunOnce(() =>
            {
                _indicatorRetry = null;
                if (_attached && version == Volatile.Read(ref _indicatorUpdateVersion))
                    UpdateTabIndicator(version, retryCount + 1);
            }, TimeSpan.FromMilliseconds(16));
            return;
        }

        var animate = _indicatorPositioned && !Motion.IsReduced(IsMotionReduced);
        SetIndicator(indicator, origin.X, label.Bounds.Width, animate);
        _indicatorPositioned = true;
    }

    private static void SetIndicator(Border indicator, double x, double width, bool animate)
    {
        var transitions = indicator.Transitions;
        if (!animate) indicator.Transitions = null;

        var translate = TransformOperations.CreateBuilder(1);
        translate.AppendTranslate(x, 0);
        indicator.Width = Math.Max(0, width);
        indicator.RenderTransform = translate.Build();

        if (!animate) indicator.Transitions = transitions;
    }

    private void UpdateAccentPseudoClasses(GameTheme accent)
    {
        PseudoClasses.Set(":endfield", accent is GameTheme.Endfield or GameTheme.Theme3);
        PseudoClasses.Set(":arknights", accent == GameTheme.Arknights);
        PseudoClasses.Set(":popucom", accent == GameTheme.Popucom);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
