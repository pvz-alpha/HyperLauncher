using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Composition;
using HyperLauncher.ViewModels;
using HyperSDK.Models;

namespace HyperLauncher.Controls;

/// <summary>公告列表视图，处理滚动边界和页签指示线的视觉同步。</summary>
public partial class NoticePanel : UserControl
{
    public static readonly StyledProperty<GameTheme> AccentProperty =
        AvaloniaProperty.Register<NoticePanel, GameTheme>(nameof(Accent), defaultValue: GameTheme.Endfield);

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<NoticePanel, bool>(nameof(IsMotionReduced));

    private IDisposable? _activation;
    private NoticePanelViewModel? _observedViewModel;
    private IDisposable? _indicatorRetry;
    private bool _attached;
    private bool _indicatorPositioned;
    private int _indicatorUpdateVersion;

    public NoticePanel()
    {
        InitializeComponent();

        DataContext = AppHost.Get<NoticePanelViewModel>();
        UpdateAccentPseudoClasses(Accent);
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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AccentProperty) UpdateAccentPseudoClasses(Accent);
        else if (change.Property == IsMotionReducedProperty) QueueTabIndicatorUpdate();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Activate();
        Dispatcher.UIThread.Post(UpdateBottomFade, DispatcherPriority.Loaded);
        QueueTabIndicatorUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Deactivate();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_attached) return;

        Deactivate();
        Activate();
        Dispatcher.UIThread.Post(UpdateBottomFade, DispatcherPriority.Loaded);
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
    }

    private void Deactivate()
    {
        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _observedViewModel = null;
        }

        _activation?.Dispose();
        _activation = null;
        _indicatorRetry?.Dispose();
        _indicatorRetry = null;
        Interlocked.Increment(ref _indicatorUpdateVersion);
        _indicatorPositioned = false;
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateBottomFade();

    private void UpdateBottomFade()
    {
        var scroll = this.FindControl<ScrollViewer>("NoticeScroll");
        var fade = this.FindControl<Border>("BottomFade");
        if (scroll is null || fade is null) return;

        const double tolerance = 1;
        var remaining = scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;
        fade.IsVisible = remaining > tolerance;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NoticePanelViewModel.SelectedTab) or
            nameof(NoticePanelViewModel.ShowTabStrip))
        {
            QueueTabIndicatorUpdate();
        }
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
