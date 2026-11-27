using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace HyperLauncher.Controls.Rendering;

/// <summary>
/// 解码线程的帧节拍等待器。默认 15.6ms 计时器精度下 <see cref="Thread.Sleep(int)"/> 会越过帧时刻，
/// 用 Yield 补齐又会空转占核；高精度可等待计时器（Windows 10 1803+）可在亚毫秒精度内阻塞且不改全局计时器精度。
/// </summary>
internal sealed unsafe class HighResolutionWaiter : IDisposable
{
    private HANDLE _timer;

    public HighResolutionWaiter()
    {
        _timer = PInvoke.CreateWaitableTimerEx(null, null, PInvoke.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            (uint)SYNCHRONIZATION_ACCESS_RIGHTS.TIMER_ALL_ACCESS);
    }

    public void Wait(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;

        if (_timer.IsNull)
        {
            // 旧系统不支持高精度计时器时退回普通睡眠，宁可略晚也不空转。
            Thread.Sleep(Math.Max(1, (int)Math.Ceiling(duration.TotalMilliseconds)));
            return;
        }

        // 负值表示相对时间，单位 100ns。
        var dueTime = -Math.Max(1, duration.Ticks);
        if (!PInvoke.SetWaitableTimer(_timer, in dueTime, 0, null, null, false))
        {
            Thread.Sleep(1);
            return;
        }

        if (PInvoke.WaitForSingleObject(_timer, PInvoke.INFINITE) != WAIT_EVENT.WAIT_OBJECT_0)
            Thread.Sleep(1);
    }

    public void Dispose()
    {
        if (_timer.IsNull) return;
        _ = PInvoke.CloseHandle(_timer);
        _timer = default;
    }
}
