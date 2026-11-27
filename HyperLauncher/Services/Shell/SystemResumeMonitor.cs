using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace HyperLauncher.Services.Shell;

internal sealed class SystemResumeMonitor : IDisposable
{
    private readonly Window _window;
    private readonly Action _refresh;
    private HWND _registered;
    private bool _disposed;

    public SystemResumeMonitor(Window window, Action refresh)
    {
        _window = window;
        _refresh = refresh;
        _window.Opened += OnOpened;
        _window.Closed += OnClosed;
        Win32Properties.AddWndProcHookCallback(window, OnMessage);
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        if (_registered != default || _window.TryGetPlatformHandle() is not { Handle: var handle }) return;
        var hwnd = new HWND(handle);
        if (PInvoke.WTSRegisterSessionNotification(hwnd, PInvoke.NOTIFY_FOR_THIS_SESSION)) _registered = hwnd;
    }

    private nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if ((message, (uint)wParam) is
            (PInvoke.WM_POWERBROADCAST, PInvoke.PBT_APMRESUMEAUTOMATIC) or
            (PInvoke.WM_WTSSESSION_CHANGE, PInvoke.WTS_SESSION_UNLOCK))
            RequestRefresh();

        return 0;
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (args.IsAvailable) RequestRefresh();
    }

    private void RequestRefresh() => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) _refresh();
    });

    private void OnClosed(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Opened -= OnOpened;
        _window.Closed -= OnClosed;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        Win32Properties.RemoveWndProcHookCallback(_window, OnMessage);
        if (_registered != default) PInvoke.WTSUnRegisterSessionNotification(_registered);
    }
}
