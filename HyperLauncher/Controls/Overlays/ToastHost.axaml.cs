using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;

namespace HyperLauncher.Controls.Overlays;

/// <summary>
/// 应用级轻量通知宿主；通知以独立条目排队显示，不参与对话框的模态焦点链。
/// </summary>
public partial class ToastHost : UserControl
{
    private IDisposable? _activation;
    private bool _attached;

    public ToastHost()
    {
        InitializeComponent();

        DataContext = new ToastHostViewModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Activate();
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

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}

public sealed class ToastHostViewModel : ReactiveObject, IActivatableViewModel
{

    public const int MaxVisible = 4;

    private readonly IToastService _toasts;
    private readonly ISettingsService _settings;

    private bool _reduceMotion;

    public ToastHostViewModel()
        : this(Resolve<IToastService>(), Resolve<ISettingsService>())
    {
    }

    public ToastHostViewModel(
        IToastService toasts,
        ISettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(toasts);
        ArgumentNullException.ThrowIfNull(settings);

        _toasts = toasts;
        _settings = settings;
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

        Toasts.Add(new ToastEntry(toast, Remove, ReduceMotion));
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
        bool reduceMotion)
    {
        ArgumentNullException.ThrowIfNull(toast);
        ArgumentNullException.ThrowIfNull(remove);

        _remove = remove;
        Message = toast.Message;
        Kind = toast.Kind;
        ReduceMotion = reduceMotion;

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

    public IBrush? AccentBrush => ToastVisuals.GetAccentBrush(Kind);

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
    public static IBrush? GetAccentBrush(ToastKind kind)
    {
        var key = kind switch
        {
            ToastKind.Success => "HlSuccessBrush",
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
