using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.Controls;

/// <summary>
/// 应用级轻量通知宿主；通知以独立条目排队显示，不参与对话框的模态焦点链。
/// </summary>
public partial class ToastHost : UserControl
{
    private IDisposable? _activation;
    private bool _attached;
    private readonly Panel _toastRoot;

    public ToastHost()
    {
        InitializeComponent();

        _toastRoot = this.GetControl<Panel>("ToastRoot");
        DataContext = new ToastHostViewModel();
        _toastRoot.DataContext = DataContext;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        HoistIntoOverlayLayer();
        Activate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Deactivate();
        DropFromOverlayLayer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _toastRoot.DataContext = DataContext;
        if (!_attached) return;

        Deactivate();
        Activate();
    }

    private void Activate()
    {
        if (!_attached) return;
        if (DataContext is ToastHostViewModel vm) _activation = vm.Activator.Activate();
    }

    private void Deactivate()
    {
        _activation?.Dispose();
        _activation = null;
    }

    // 对话框也位于 OverlayLayer；通知放入同一层并提高 ZIndex，避免模态遮罩压住反馈。
    private void HoistIntoOverlayLayer()
    {
        var overlay = OverlayLayer.GetOverlayLayer(this);
        if (overlay is null || (_toastRoot.Parent is not null && !ReferenceEquals(_toastRoot.Parent, this))) return;

        _toastRoot.DataContext = DataContext;
        Content = null;
        overlay.Children.Add(_toastRoot);
    }

    private void DropFromOverlayLayer()
    {
        if (_toastRoot.Parent is not OverlayLayer overlay) return;

        overlay.Children.Remove(_toastRoot);
        _toastRoot.DataContext = null;
        Content = _toastRoot;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}

public sealed class ToastHostViewModel : ReactiveObject, IActivatableViewModel
{

    public const int MaxVisible = 4;

    private readonly IToastService _toasts;
    private readonly ISettingsService _settings;
    private readonly IGameSelectionService? _selection;

    private bool _reduceMotion;
    private GameTheme? _theme;

    public ToastHostViewModel()
        : this(Resolve<IToastService>(), Resolve<ISettingsService>(), Resolve<IGameSelectionService>())
    {
    }

    public ToastHostViewModel(
        IToastService toasts,
        ISettingsService settings,
        IGameSelectionService? selection = null)
    {
        ArgumentNullException.ThrowIfNull(toasts);
        ArgumentNullException.ThrowIfNull(settings);

        _toasts = toasts;
        _settings = settings;
        _selection = selection;
        _theme = _selection?.CurrentGame?.Theme;
        _reduceMotion = Motion.IsReduced(settings.Launcher.ReduceMotion);

        this.WhenActivated(disposables =>
        {
            _toasts.Toasts
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(Show)
                .DisposeWith(disposables);

            _settings.LauncherChanged
                .Select(static s => s.ReduceMotion)
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(v => ReduceMotion = Motion.IsReduced(v))
                .DisposeWith(disposables);

            if (_selection is not null)
            {
                _selection.Current
                    .ObserveOn(AvaloniaScheduler.Instance)
                    .Subscribe(game =>
                    {
                        _theme = game?.Theme;
                        foreach (var entry in Toasts) entry.SetTheme(_theme);
                    })
                    .DisposeWith(disposables);
            }

            new ActionDisposable(Clear).DisposeWith(disposables);
        });
    }

    public ViewModelActivator Activator { get; } = new();

    public ObservableCollection<ToastEntry> Toasts { get; } = [];

    public bool ReduceMotion
    {
        get => _reduceMotion;
        private set => this.RaiseAndSetIfChanged(ref _reduceMotion, value);
    }

    public void Show(Toast toast)
    {
        ArgumentNullException.ThrowIfNull(toast);
        if (string.IsNullOrWhiteSpace(toast.Message)) return;

        foreach (var existing in Toasts)
        {
            if (existing.Kind != toast.Kind ||
                !string.Equals(existing.Message, toast.Message, StringComparison.Ordinal))
            {
                continue;
            }

            existing.Repeat(toast.Lifetime);
            return;
        }

        while (Toasts.Count >= MaxVisible) Remove(Toasts[0]);

        Toasts.Add(new ToastEntry(toast, Remove, ReduceMotion, _theme));
    }

    public void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null) =>
        Show(new Toast(message, kind, duration));

    private void Remove(ToastEntry entry)
    {
        if (!Toasts.Remove(entry)) return;
        entry.Dispose();
    }

    private void Clear()
    {
        foreach (var entry in Toasts) entry.Dispose();
        Toasts.Clear();
    }

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

public sealed class ToastEntry : ReactiveObject, IDisposable
{

    public const double BarWidth = 293;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);

    private readonly Action<ToastEntry> _remove;
    private readonly DispatcherTimer _timer;

    private TimeSpan _lifetime;
    private TimeSpan _remaining;
    private bool _isHovered;
    private int _count = 1;
    private bool _disposed;

    public ToastEntry(
        Toast toast,
        Action<ToastEntry> remove,
        bool reduceMotion,
        GameTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(toast);
        ArgumentNullException.ThrowIfNull(remove);

        _remove = remove;
        Message = toast.Message;
        Kind = toast.Kind;
        ReduceMotion = reduceMotion;
        _theme = theme;

        _lifetime = toast.Lifetime > TimeSpan.Zero ? toast.Lifetime : TimeSpan.FromSeconds(3);
        _remaining = _lifetime;

        Dismiss = ReactiveCommand.Create(() => _remove(this));
        Dismiss.ThrownExceptions.Subscribe(static ex => Trace.WriteLine($"[toast] dismiss failed: {ex}"));

        _timer = new DispatcherTimer { Interval = TickInterval };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    public string Message { get; }

    public ToastKind Kind { get; }

    private GameTheme? _theme;

    /// <summary>按当前游戏主题解析通知强调色；切换游戏时由宿主刷新。</summary>
    public IBrush? AccentBrush => ToastVisuals.GetAccentBrush(Kind, _theme);

    public bool ReduceMotion { get; }

    public bool AllowMotion => !ReduceMotion;

    public ReactiveCommand<RxVoid, RxVoid> Dismiss { get; }

    public int Count
    {
        get => _count;
        private set
        {
            this.RaiseAndSetIfChanged(ref _count, value);
            this.RaisePropertyChanged(nameof(HasRepeats));
            this.RaisePropertyChanged(nameof(CountBadge));
        }
    }

    public bool HasRepeats => _count > 1;

    public string CountBadge => "\u00d7" + _count.ToString(CultureInfo.CurrentCulture);

    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            this.RaiseAndSetIfChanged(ref _isHovered, value);
            this.RaisePropertyChanged(nameof(IsPaused));
        }
    }

    public bool IsPaused => _isHovered;

    public double Remaining => _lifetime > TimeSpan.Zero
        ? Math.Clamp(_remaining / _lifetime, 0d, 1d)
        : 0d;

    public double LifetimeWidth => Math.Max(0d, Remaining * BarWidth);

    public void Repeat(TimeSpan lifetime)
    {
        if (_disposed) return;

        if (lifetime > _lifetime) _lifetime = lifetime;
        _remaining = _lifetime;
        Count++;
        RaiseRemaining();
    }

    internal void SetTheme(GameTheme? theme)
    {
        if (_theme == theme) return;
        _theme = theme;
        this.RaisePropertyChanged(nameof(AccentBrush));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _timer.Stop();
        _timer.Tick -= OnTick;
        Dismiss.Dispose();
    }

    internal void Advance(TimeSpan elapsed)
    {
        if (_disposed || IsPaused) return;

        _remaining -= elapsed;
        RaiseRemaining();

        if (_remaining > TimeSpan.Zero) return;
        _remaining = TimeSpan.Zero;
        _remove(this);
    }

    private void OnTick(object? sender, EventArgs e) => Advance(TickInterval);

    private void RaiseRemaining()
    {
        this.RaisePropertyChanged(nameof(Remaining));
        this.RaisePropertyChanged(nameof(LifetimeWidth));
    }
}

public static class ToastVisuals
{
    public static IBrush? GetAccentBrush(ToastKind kind, GameTheme? theme)
    {
        var key = kind switch
        {
            ToastKind.Success => theme switch
            {
                GameTheme.Endfield or GameTheme.Theme3 => "HlAccentEndfieldBrush",
                GameTheme.Arknights => "HlAccentArknightsBrush",
                GameTheme.Popucom => "HlAccentPopucomBrush",
                _ => "HlAccentBrush",
            },
            ToastKind.Warning => "HlWarningBrush",
            ToastKind.Error => "HlErrorBrush",
            _ => "HlTextSecondaryBrush",
        };

        return Brush(key);
    }

    public static FuncValueConverter<ToastKind, string> Glyph { get; } = new(static kind => kind switch
    {
        ToastKind.Success => "\uE73E",
        ToastKind.Warning => "\uE7BA",
        ToastKind.Error => "\uEA39",
        _ => "\uE946",
    });

    private static IBrush? Brush(string key) =>
        Application.Current is { } app && app.TryFindResource(key, out var resource)
            ? resource as IBrush
            : null;
}
