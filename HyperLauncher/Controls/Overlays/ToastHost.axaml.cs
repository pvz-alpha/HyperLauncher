using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Notifications;
using HyperSDK.Abstractions;

namespace HyperLauncher.Controls.Overlays;

/// <summary>
/// 应用级轻量提示宿主；还原官方 CToastWnd 顶部居中单点覆盖与淡入淡出生命周期，不参与模态焦点链。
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

        // 官方 CToastWnd 每次固定在主窗顶部居中 y=40 弹出并置顶；应用内保持单条顶部居中显示，新提示替换旧提示。
        Clear();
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

/// <summary>
/// 单条提示状态机，对齐官方 CFadeWnd（0x140208000–0x140208620）：
/// 200ms 线性淡入 -> 2000ms 停留（悬停时暂停，若在淡出中悬停则 200ms 淡入恢复，移出后重置 2000ms）-> 200ms 线性淡出销毁。
/// </summary>
public sealed class ToastEntry : ReactiveObject, IDisposable
{
    public static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(200);

    private readonly Action<ToastEntry> _remove;
    private readonly TimeSpan _lifetime;
    private readonly DispatcherTimer _phaseTimer;

    private Phase _phase;
    private double _opacity;
    private bool _isHovered;
    private bool _entered;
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
        ReduceMotion = reduceMotion;
        _lifetime = toast.Lifetime > TimeSpan.Zero ? toast.Lifetime : Toast.DefaultDuration;

        _phaseTimer = new DispatcherTimer();
        _phaseTimer.Tick += OnPhaseTimerTick;

        if (reduceMotion)
        {
            _opacity = 1d;
            _phase = Phase.Visible;
            _entered = true;
            StartHoldTimer();
        }
        else
        {
            _opacity = 0d;
            _phase = Phase.FadingIn;
        }
    }

    public string Message { get; }

    public bool ReduceMotion { get; }

    public bool AllowMotion => !ReduceMotion;

    public double Opacity
    {
        get => _opacity;
        private set => this.RaiseAndSetIfChanged(ref _opacity, value);
    }

    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_disposed || _isHovered == value) return;
            _isHovered = value;
            this.RaisePropertyChanged();

            if (value)
            {
                // 对齐 CFadeWnd::enterEvent (0x140208540)：停止停留计时；若正在淡出则中断淡出并 200ms 淡入回 1.0。
                if (_phase == Phase.Visible)
                {
                    _phaseTimer.Stop();
                }
                else if (_phase == Phase.FadingOut)
                {
                    _phaseTimer.Stop();
                    if (ReduceMotion)
                    {
                        _phase = Phase.Visible;
                        Opacity = 1d;
                    }
                    else
                    {
                        _phase = Phase.FadingIn;
                        Opacity = 1d;
                        StartPhaseTimer(FadeDuration);
                    }
                }
            }
            else
            {
                // 对齐 CFadeWnd::leaveEvent (0x140208620)：若未在淡入中，重新启动 2000ms 停留计时。
                if (_phase == Phase.Visible)
                    StartHoldTimer();
            }
        }
    }

    internal void BeginEnter()
    {
        if (_disposed || _entered) return;
        _entered = true;

        if (ReduceMotion)
        {
            _phase = Phase.Visible;
            Opacity = 1d;
            if (!_isHovered) StartHoldTimer();
            return;
        }

        _phase = Phase.FadingIn;
        Opacity = 1d;
        StartPhaseTimer(FadeDuration);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _phase = Phase.Disposed;

        _phaseTimer.Stop();
        _phaseTimer.Tick -= OnPhaseTimerTick;
    }

    private void StartHoldTimer()
    {
        if (_disposed || _isHovered) return;
        StartPhaseTimer(_lifetime);
    }

    private void StartPhaseTimer(TimeSpan interval)
    {
        _phaseTimer.Stop();
        _phaseTimer.Interval = interval;
        _phaseTimer.Start();
    }

    private void OnPhaseTimerTick(object? sender, EventArgs e)
    {
        _phaseTimer.Stop();
        if (_disposed) return;

        switch (_phase)
        {
            case Phase.FadingIn:
                _phase = Phase.Visible;
                if (!_isHovered) StartHoldTimer();
                break;

            case Phase.Visible:
                if (_isHovered) break;
                if (ReduceMotion)
                {
                    _remove(this);
                }
                else
                {
                    _phase = Phase.FadingOut;
                    Opacity = 0d;
                    StartPhaseTimer(FadeDuration);
                }
                break;

            case Phase.FadingOut:
                _remove(this);
                break;
        }
    }

    private enum Phase
    {
        FadingIn,
        Visible,
        FadingOut,
        Disposed,
    }
}
