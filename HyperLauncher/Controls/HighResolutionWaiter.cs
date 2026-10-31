using System.Runtime.InteropServices;

namespace HyperLauncher.Controls;

/// <summary>
/// 解码线程的帧节拍等待器。默认 15.6ms 计时器精度下 <see cref="Thread.Sleep(int)"/> 会越过帧时刻，
/// 用 Yield 补齐又会空转占核；高精度可等待计时器（Windows 10 1803+）可在亚毫秒精度内阻塞且不改全局计时器精度。
/// </summary>
internal sealed unsafe partial class HighResolutionWaiter : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const uint Infinite = 0xFFFFFFFF;

    private nint _timer;

    public HighResolutionWaiter()
    {
        _timer = CreateWaitableTimerExW(0, 0, CreateWaitableTimerHighResolution, TimerAllAccess);
    }

    public void Wait(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;

        if (_timer == 0)
        {
            // 旧系统不支持高精度计时器时退回普通睡眠，宁可略晚也不空转。
            Thread.Sleep(Math.Max(1, (int)Math.Ceiling(duration.TotalMilliseconds)));
            return;
        }

        // 负值表示相对时间，单位 100ns。
        var dueTime = -Math.Max(1, duration.Ticks);
        if (SetWaitableTimer(_timer, &dueTime, 0, 0, 0, 0) == 0)
        {
            Thread.Sleep(1);
            return;
        }

        WaitForSingleObject(_timer, Infinite);
    }

    public void Dispose()
    {
        var timer = Interlocked.Exchange(ref _timer, 0);
        if (timer != 0) CloseHandle(timer);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetWaitableTimer(nint timer, long* dueTime, int period, nint completion, nint argument, int resume);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);
}
