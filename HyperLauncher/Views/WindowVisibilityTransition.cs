using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Windows.Win32;

namespace HyperLauncher.Views;

/// <summary>控制主窗口在任务栏和托盘之间切换时的透明度。</summary>
internal sealed class WindowVisibilityTransition : Animatable
{
    // 官方每 10ms 增减 10 级透明度，26 次走完全程。
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(260);
    private static readonly StyledProperty<double> FadeOpacityProperty =
        AvaloniaProperty.Register<WindowVisibilityTransition, double>("FadeOpacity", 1);

    private readonly Window _window;
    private readonly Func<bool> _useMotion;
    private readonly Transitions _fade = [new DoubleTransition { Property = FadeOpacityProperty, Duration = FadeDuration }];
    private IDisposable? _finishFade;
    private Destination _destination;

    public WindowVisibilityTransition(Window window, Func<bool> useMotion)
    {
        _window = window;
        _useMotion = useMotion;
        _window.PropertyChanged += OnWindowStateChanged;
        _window.Closed += OnWindowClosed;
        Win32Properties.AddWndProcHookCallback(_window, OnWindowMessage);
    }

    public void Minimize()
    {
        if (_window.IsVisible && _window.WindowState != WindowState.Minimized)
            Conceal(Destination.Taskbar);
    }

    public void HideToTray()
    {
        if (_window.IsVisible) Conceal(Destination.Tray);
    }

    public void ShowAndActivate()
    {
        var reversingFade = _finishFade is not null;
        CancelPendingConcealment();

        var wasHidden = !_window.IsVisible;
        if (wasHidden)
        {
            SetOpacity(_useMotion() ? 0 : 1, animate: false);
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;

        if (wasHidden || reversingFade) SetOpacity(1, _useMotion());
        _window.Activate();
    }

    private void Conceal(Destination destination)
    {
        if (_finishFade is not null)
        {
            if (destination == Destination.Tray) _destination = destination;
            return;
        }

        _destination = destination;
        if (!_useMotion() || _window.WindowState == WindowState.Minimized)
        {
            FinishConcealment();
            return;
        }

        SetOpacity(0, animate: true);
        _finishFade = DispatcherTimer.RunOnce(FinishConcealment, FadeDuration);
    }

    private void FinishConcealment()
    {
        CancelPendingConcealment();
        // 保持透明直到系统恢复窗口，避免先露出一帧全亮内容。
        SetOpacity(0, animate: false);
        if (_destination == Destination.Tray) _window.Hide();
        else _window.WindowState = WindowState.Minimized;
    }

    private void OnWindowStateChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Window.WindowStateProperty) return;

        if (e.GetNewValue<WindowState>() == WindowState.Minimized)
        {
            CancelPendingConcealment();
            SetOpacity(0, animate: false);
        }
        else if (e.GetOldValue<WindowState>() == WindowState.Minimized && _window.IsVisible)
        {
            SetOpacity(1, _useMotion());
        }
    }

    private nint OnWindowMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != PInvoke.WM_SYSCOMMAND || handled) return 0;

        switch ((uint)wParam & 0xFFF0)
        {
            case PInvoke.SC_MINIMIZE when _window.IsVisible && _window.WindowState != WindowState.Minimized && _useMotion():
                handled = true;
                Minimize();
                break;
            case PInvoke.SC_RESTORE when _finishFade is not null:
                CancelPendingConcealment();
                SetOpacity(1, _useMotion());
                break;
        }
        return 0;
    }

    private void SetOpacity(double value, bool animate)
    {
        Transitions = animate ? _fade : null;
        SetValue(FadeOpacityProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != FadeOpacityProperty) return;

        // 在整棵窗口视觉树合成完成后统一应用 Alpha。Skia 默认让 Visual.Opacity 逐项混合。
        var opacity = change.GetNewValue<double>();
        _window.OpacityMask = opacity >= 1 ? null : new ImmutableSolidColorBrush(Colors.Black, opacity);
    }

    private void CancelPendingConcealment()
    {
        _finishFade?.Dispose();
        _finishFade = null;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        CancelPendingConcealment();
        Transitions = null;
        Win32Properties.RemoveWndProcHookCallback(_window, OnWindowMessage);
        _window.PropertyChanged -= OnWindowStateChanged;
        _window.Closed -= OnWindowClosed;
    }

    private enum Destination
    {
        Taskbar,
        Tray
    }
}
