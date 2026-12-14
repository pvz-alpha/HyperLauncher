using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using HyperLauncher.Presentation;
using HyperLauncher.ViewModels.Home;
using HyperLauncher.Composition;

namespace HyperLauncher.Controls.Home;

/// <summary>主页轮播图视图，只负责把轮播 ViewModel 投影为水平滑动视觉。</summary>
public partial class BannerCarousel : UserControl
{
    private readonly MultipleDisposable _windowHooks = [];

    private IDisposable? _activation;
    private BannerCarouselViewModel? _motionViewModel;
    private bool _attached;

    public BannerCarousel()
    {
        InitializeComponent();

        DataContext = AppHost.GetForDesign<BannerCarouselViewModel>();
    }

    private BannerCarouselViewModel? ViewModel => DataContext as BannerCarouselViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;

        ApplyThemeInterval();
        ApplyMotionPreference();
        HookWindowVisibility(TopLevel.GetTopLevel(this) as Window);
        Activate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Deactivate();
        _windowHooks.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_attached) return;

        Deactivate();
        _windowHooks.Clear();
        ApplyThemeInterval();
        ApplyMotionPreference();
        HookWindowVisibility(TopLevel.GetTopLevel(this) as Window);
        Activate();
    }

    private void OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (ViewModel is { } vm) vm.IsPointerOver = true;
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (ViewModel is { } vm) vm.IsPointerOver = false;
    }

    private void OnSlidePressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        vm.Open.Execute().Subscribe();
    }

    private void ApplyThemeInterval()
    {
        if (ViewModel is not { } vm) return;
        if (this.TryFindResource("HlCarouselInterval", out var value) && value is TimeSpan interval)
        {
            vm.AutoplayInterval = interval;
        }
    }

    private void ApplyMotionPreference()
    {
        var stage = this.FindControl<TransitioningContentControl>("Stage");
        if (stage is null) return;

        var reduced = ViewModel?.ReduceMotion ?? Motion.IsReducedByOs;

        stage.PageTransition = reduced
            ? null
            : new PageSlide(TimeSpan.FromMilliseconds(360), PageSlide.SlideAxis.Horizontal);
    }

    private void HookWindowVisibility(Window? window)
    {
        if (ViewModel is not { } vm) return;
        if (window is null)
        {
            vm.IsWindowShown = false;
            return;
        }

        void SyncWindowShown() =>
            vm.IsWindowShown = window.IsVisible && window.WindowState != WindowState.Minimized;

        SyncWindowShown();
        _windowHooks.Add(window.GetObservable(IsVisibleProperty)
            .Subscribe(_ => SyncWindowShown()));
        _windowHooks.Add(window.GetObservable(Window.WindowStateProperty)
            .Subscribe(_ => SyncWindowShown()));
    }

    private void Activate()
    {
        if (!_attached) return;
        if (ViewModel is not { } vm) return;

        _activation = vm.Activator.Activate();
        _motionViewModel = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        ApplyMotionPreference();
    }

    private void Deactivate()
    {
        _motionViewModel?.PropertyChanged -= OnViewModelPropertyChanged;
        _motionViewModel = null;

        _activation?.Dispose();
        _activation = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BannerCarouselViewModel.ReduceMotion)) ApplyMotionPreference();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
