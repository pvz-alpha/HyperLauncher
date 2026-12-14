using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Controls.Games;
using HyperLauncher.Controls.Overlays;
using HyperLauncher.ViewModels.Shell;
using HyperLauncher.Views.Pages;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HyperLauncher.Services.Shell;

/// <summary>
/// 对应官方 1.7.3 LibGamepadMouse（0x1403CAEA0 / 0x1403CB1E0 / 0x1403D1E30 / 0x1403D1E70 / 0x1403D20F0）
/// 与 CHgGamepadHelper（0x1401C8510）：基于 Microsoft GameInput v4 侧载运行库驱动左摇杆指针、
/// A 键左键点击与 X 键主按钮（支持 Xbox / DualSense / Switch Pro / 标准 HID 手柄）。
/// </summary>
internal sealed class LauncherGamepadInput
{
    private const GameInputGamepadButtons ActionButtons = GameInputGamepadButtons.A | GameInputGamepadButtons.X;
    private const double DeadZone = 0.2;
    private const double MaximumSpeed = 1200.0;
    private const double SpeedExponent = 1.5;
    private const nuint GamepadMouseExtraInfo = 0x48474D50; // "HGMP"
    private static readonly TimeSpan ActiveInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PendingUpRetryInterval = TimeSpan.FromMilliseconds(100);

    private readonly Window _window;
    private readonly uint _currentProcessId = (uint)Environment.ProcessId;
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _pendingUpTimer = new() { Interval = PendingUpRetryInterval };
    private GameInputRuntime? _runtime;
    private bool _runtimeInitAttempted;
    private nint _activeDevice;
    private GameInputGamepadButtons _previousButtons;
    private bool _armed;
    private long _lastTick;
    private double _fractionX;
    private double _fractionY;
    private MOUSE_EVENT_FLAGS _pendingButtonUp;

    public LauncherGamepadInput(Window window)
    {
        _window = window;
        _timer.Tick += OnTick;
        _pendingUpTimer.Tick += (_, _) => ReleasePendingClick();
        window.Activated += (_, _) => Start();
        window.Deactivated += (_, _) => ScheduleForegroundCheck();
        window.Closed += (_, _) => Shutdown();
    }

    private void Start()
    {
        if (!_runtimeInitAttempted)
        {
            _runtimeInitAttempted = true;
            _runtime = GameInputRuntime.TryCreate();
        }

        if (_runtime is null) return;

        if (!_timer.IsEnabled)
        {
            ResetControllerState();
            _lastTick = Stopwatch.GetTimestamp();
            _timer.Interval = ActiveInterval;
            _timer.Start();
        }
    }

    private void ScheduleForegroundCheck() => Dispatcher.UIThread.Post(() =>
    {
        if (!IsCurrentProcessForeground(out _))
            Stop();
    }, DispatcherPriority.Background);

    private void Stop()
    {
        _timer.Stop();
        _pendingUpTimer.Stop();
        ReleasePendingClick();
        ResetControllerState();
    }

    private void Shutdown()
    {
        Stop();
        _runtime?.Dispose();
        _runtime = null;
    }

    private void ResetControllerState()
    {
        _activeDevice = 0;
        _previousButtons = GameInputGamepadButtons.None;
        _armed = false;
        _fractionX = _fractionY = 0;
    }

    private void OnTick(object? sender, EventArgs args)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Math.Min(Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds, 0.05);
        _lastTick = now;

        if (_runtime is null || !IsCurrentProcessForeground(out var foregroundWindow))
        {
            Stop();
            return;
        }

        ReleasePendingClick();

        if (!_runtime.TryGetCurrentGamepadState(out var state, out var deviceToken))
        {
            ResetControllerState();
            _timer.Interval = ProbeInterval;
            return;
        }

        if (deviceToken != _activeDevice)
        {
            _activeDevice = deviceToken;
            _previousButtons = GameInputGamepadButtons.None;
            _armed = false;
            _fractionX = _fractionY = 0;
        }

        _timer.Interval = ActiveInterval;

        var buttons = state.Buttons & ActionButtons;
        var stickMoved = IsStickMoved(state);
        var pressed = _armed ? buttons & ~_previousButtons : GameInputGamepadButtons.None;
        _armed |= buttons == GameInputGamepadButtons.None && !stickMoved;
        _previousButtons = buttons;

        if (stickMoved) MovePointer(state, elapsed);
        else _fractionX = _fractionY = 0;

        // 对应 0x1403D1E30 / 0x1403CDF10：只要本进程窗口处于前台即可移动光标和执行 A 键点击（含弹窗与验证窗口）。
        if ((pressed & GameInputGamepadButtons.A) != 0)
            ClickPrimaryMouseButton();
        if ((pressed & GameInputGamepadButtons.X) != 0)
            InvokePrimaryAction(foregroundWindow);
    }

    private unsafe bool IsCurrentProcessForeground(out HWND foregroundWindow)
    {
        foregroundWindow = PInvoke.GetForegroundWindow();
        if (foregroundWindow == default) return false;

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(foregroundWindow, &pid);
        return pid == _currentProcessId;
    }

    private static bool IsStickMoved(in GameInputGamepadState state) =>
        double.Hypot(state.LeftThumbstickX, state.LeftThumbstickY) > DeadZone;

    /// <summary>
    /// 对应 0x1403CB1E0 / 0x1403D1E70：使用死区 0.2、最大速度 1200 px/s、1.5 次幂曲线，
    /// 在 Per-Monitor V2 DPI 上下文中按物理坐标移动光标并限制在虚拟桌面范围内。
    /// </summary>
    private void MovePointer(in GameInputGamepadState state, double elapsed)
    {
        double x = state.LeftThumbstickX;
        double y = -state.LeftThumbstickY;
        var magnitude = double.Hypot(x, y);
        if (magnitude <= DeadZone) return;

        var clampedMag = Math.Min(magnitude, 1.0);
        var strength = Math.Clamp((clampedMag - DeadZone) / (1.0 - DeadZone), 0.0, 1.0);
        var distance = MaximumSpeed * Math.Pow(strength, SpeedExponent) * elapsed / magnitude;
        _fractionX += x * distance;
        _fractionY += y * distance;
        var dx = (int)_fractionX;
        var dy = (int)_fractionY;
        if (dx == 0 && dy == 0) return;

        _fractionX -= dx;
        _fractionY -= dy;

        var previousDpi = PInvoke.SetThreadDpiAwarenessContext(new DPI_AWARENESS_CONTEXT((nint)(-4)));
        try
        {
            if (!PInvoke.GetPhysicalCursorPos(out var pointer))
                return;

            var minX = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
            var minY = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
            var width = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
            var height = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);
            var maxX = minX + Math.Max(1, width) - 1;
            var maxY = minY + Math.Max(1, height) - 1;

            _ = PInvoke.SetPhysicalCursorPos(
                Math.Clamp(pointer.X + dx, minX, maxX),
                Math.Clamp(pointer.Y + dy, minY, maxY));
        }
        finally
        {
            if (previousDpi != default)
                _ = PInvoke.SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private unsafe void ClickPrimaryMouseButton()
    {
        if (_pendingButtonUp != 0) return;
        var swapped = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_SWAPBUTTON) != 0;
        if (PInvoke.GetAsyncKeyState(swapped ? 2 : 1) < 0) return;
        var down = swapped ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTDOWN;
        var up = swapped ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTUP : MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTUP;
        Span<INPUT> click = [MouseInput(down), MouseInput(up)];
        fixed (INPUT* input = click)
        {
            if (PInvoke.SendInput(2, input, sizeof(INPUT)) == 1)
            {
                _pendingButtonUp = up;
                _pendingUpTimer.Start();
            }
        }
    }

    private unsafe void ReleasePendingClick()
    {
        if (_pendingButtonUp == 0) return;
        var input = MouseInput(_pendingButtonUp);
        if (PInvoke.SendInput(1, &input, sizeof(INPUT)) == 1)
        {
            _pendingButtonUp = 0;
            _pendingUpTimer.Stop();
        }
    }

    /// <summary>对应 0x1401C8510：X 键仅在主窗可见、未最小化、无模态弹层且前台为主窗或其子窗时触发主按钮。</summary>
    private void InvokePrimaryAction(HWND foregroundWindow)
    {
        var mainHwnd = new HWND(_window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        if (mainHwnd == default || !_window.IsVisible || _window.WindowState == WindowState.Minimized || !_window.IsEnabled)
            return;
        if (foregroundWindow != mainHwnd && !PInvoke.IsChild(mainHwnd, foregroundWindow))
            return;

        if (_window.DataContext is not MainViewModel { CurrentPage: AppPage.GameHome, IsAccountMenuOpen: false } ||
            HoverPopup.HasModalLayer(_window)) return;

        var home = _window.FindDescendantOfType<GameHomeView>();
        if (home is null || home.GetVisualDescendants().OfType<Popup>().Any(static popup => popup.IsOpen && popup.IsHitTestVisible))
            return;

        if (home.FindControl<PrimaryActionButton>("MainActionButton") is
            { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Command: { } command } button &&
            command.CanExecute(button.CommandParameter))
            command.Execute(button.CommandParameter);
    }

    private static INPUT MouseInput(MOUSE_EVENT_FLAGS flags) => new()
    {
        type = INPUT_TYPE.INPUT_MOUSE,
        Anonymous = new()
        {
            mi = new()
            {
                dwFlags = flags,
                dwExtraInfo = GamepadMouseExtraInfo,
            },
        },
    };
}
