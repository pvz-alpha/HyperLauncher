using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using HyperLauncher.ViewModels;
using ReactiveUI;

namespace HyperLauncher.Controls;

public partial class BannerCarousel : UserControl
{
    private readonly CompositeDisposableLite _windowHooks = new();

    private IDisposable? _activation;
    private BannerCarouselViewModel? _motionViewModel;
    private bool _attached;

    public BannerCarousel()
    {
        InitializeComponent();

        DataContext = new BannerCarouselViewModel();
    }

    private BannerCarouselViewModel? ViewModel => DataContext as BannerCarouselViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;

        ApplyThemeInterval();
        ApplyMotionPreference();
        HookWindowActivation(TopLevel.GetTopLevel(this) as WindowBase);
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
        ApplyThemeInterval();
        ApplyMotionPreference();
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
            : new CrossFade(TimeSpan.FromMilliseconds(250));
    }

    private void HookWindowActivation(WindowBase? window)
    {
        if (ViewModel is not { } vm || window is null) return;

        vm.IsWindowActive = window.IsActive;
        _windowHooks.Add(window.GetObservable(WindowBase.IsActiveProperty)
            .Subscribe(active => vm.IsWindowActive = active));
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
        if (_motionViewModel is not null)
        {
            _motionViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _motionViewModel = null;
        }

        _activation?.Dispose();
        _activation = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BannerCarouselViewModel.ReduceMotion)) ApplyMotionPreference();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}

internal sealed class CompositeDisposableLite
{
    private readonly List<IDisposable> _items = [];

    public void Add(IDisposable item) => _items.Add(item);

    public void Clear()
    {
        foreach (var item in _items) item.Dispose();
        _items.Clear();
    }
}
