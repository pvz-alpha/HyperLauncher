using System.Globalization;
using System.Runtime.InteropServices;
using HyperSDK.Abstractions;
using ReactiveUI.Primitives.Signals;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.ProcessStatus;
using Windows.Win32.System.Threading;

namespace HyperSDK.Platform;

/// <summary>
/// 单进程内置性能监控器（替代官方独立 GamesPerf.exe 的 CPerfMonitorMgr + CPerfSampleHelper）。
/// 以轻量级 Win32 进程计数器定期采样启动器自身与至多一个已启动游戏进程的 CPU、内存和 I/O 吞吐，
/// 无需额外子进程或管理员 ETW 会话，并通过 ITelemetry 上报 game_performance_monitor_report。
/// </summary>
public sealed class ProcessPerformanceMonitor : IProcessPerformanceMonitor
{
    private const uint StillActiveExitCode = 259; // STILL_ACTIVE
    private static readonly TimeSpan DefaultSampleInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultReportInterval = TimeSpan.FromSeconds(60);

    private readonly ITelemetry? _telemetry;
    private readonly TimeSpan _sampleInterval;
    private readonly TimeSpan _reportInterval;
    private readonly Lock _gate = new();
    private readonly Signal<ProcessPerformanceReport> _reports = new();
    private readonly Timer _timer;

    private TrackedSlot? _launcherSlot;
    private TrackedSlot? _gameSlot;
    private bool _disposed;

    public ProcessPerformanceMonitor(
        ITelemetry? telemetry = null,
        TimeSpan? sampleInterval = null,
        TimeSpan? reportInterval = null)
    {
        _telemetry = telemetry;
        _sampleInterval = sampleInterval is { TotalMilliseconds: >= 100 } s ? s : DefaultSampleInterval;
        _reportInterval = reportInterval is { TotalMilliseconds: >= 200 } r ? r : DefaultReportInterval;
        _timer = new Timer(static state => ((ProcessPerformanceMonitor)state!).OnTick(), this, Timeout.Infinite, Timeout.Infinite);
    }

    public IObservable<ProcessPerformanceReport> Reports => _reports;

    public void StartLauncherMonitor(string launcherAppCode)
    {
        if (string.IsNullOrWhiteSpace(launcherAppCode)) return;

        lock (_gate)
        {
            if (_disposed) return;
            _launcherSlot = new TrackedSlot(launcherAppCode, Environment.ProcessId, isGameProcess: false);
            EnsureTimerRunningLocked();
        }
    }

    public void TrackGameProcess(string appCode, int processId)
    {
        if (string.IsNullOrWhiteSpace(appCode) || processId <= 0) return;

        lock (_gate)
        {
            if (_disposed) return;
            // 对照官方 CPerfMgr::TryAcceptGameTask：同一时间仅维护一个游戏监控槽位
            if (_gameSlot is { } existing &&
                existing.ProcessId == processId &&
                string.Equals(existing.AppCode, appCode, StringComparison.Ordinal))
            {
                return;
            }

            _gameSlot = new TrackedSlot(appCode, processId, isGameProcess: true);
            EnsureTimerRunningLocked();
        }
    }

    public void StopGameProcess(string? appCode = null)
    {
        lock (_gate)
        {
            if (_gameSlot is null) return;
            if (!string.IsNullOrEmpty(appCode) &&
                !string.Equals(_gameSlot.AppCode, appCode, StringComparison.Ordinal))
            {
                return;
            }

            _gameSlot = null;
            if (_launcherSlot is null)
                StopTimerLocked();
        }
    }

    /// <summary>执行一次立即采样（同时供定时器和单元测试调用）。</summary>
    internal void SampleOnce(bool forceReport = false)
    {
        TrackedSlot? launcher;
        TrackedSlot? game;
        lock (_gate)
        {
            if (_disposed) return;
            launcher = _launcherSlot;
            game = _gameSlot;
        }

        if (launcher is not null)
            SampleSlot(launcher, forceReport);

        if (game is not null)
        {
            var alive = SampleSlot(game, forceReport);
            if (!alive)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_gameSlot, game))
                    {
                        _gameSlot = null;
                        if (_launcherSlot is null) StopTimerLocked();
                    }
                }
            }
        }
    }

    private void OnTick()
    {
        try
        {
            SampleOnce(forceReport: false);
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Debug, $"[perfmon] sample tick error: {ex.Message}");
        }
    }

    private bool SampleSlot(TrackedSlot slot, bool forceReport)
    {
        var now = DateTimeOffset.UtcNow;
        var sample = TryReadProcessCounters(slot.ProcessId);
        if (sample is null)
        {
            // 对照 CPerfMgr::ReleaseGameTaskIfDead：游戏进程已退出，发送最终状态并释放槽位
            var deadReport = new ProcessPerformanceReport
            {
                AppCode = slot.AppCode,
                ProcessId = slot.ProcessId,
                IsGameProcess = slot.IsGameProcess,
                IsAlive = false,
                TimestampUtc = now,
            };
            PublishReport(deadReport);
            return false;
        }

        var cpuPercent = 0.0;
        ulong readRate = 0;
        ulong writeRate = 0;

        if (slot.HasBaseline)
        {
            var elapsedSeconds = (now - slot.LastSampleTimeUtc).TotalSeconds;
            if (elapsedSeconds > 0.01)
            {
                var deltaCpuTicks = sample.Value.TotalCpuTicks >= slot.LastTotalCpuTicks
                    ? sample.Value.TotalCpuTicks - slot.LastTotalCpuTicks
                    : 0UL;
                var cpuSeconds = deltaCpuTicks / 10_000_000.0;
                var cores = Math.Max(1, Environment.ProcessorCount);
                cpuPercent = Math.Clamp(cpuSeconds / (elapsedSeconds * cores) * 100.0, 0.0, 100.0);

                var deltaRead = sample.Value.IoReadBytes >= slot.LastIoReadBytes
                    ? sample.Value.IoReadBytes - slot.LastIoReadBytes
                    : 0UL;
                var deltaWrite = sample.Value.IoWriteBytes >= slot.LastIoWriteBytes
                    ? sample.Value.IoWriteBytes - slot.LastIoWriteBytes
                    : 0UL;

                readRate = (ulong)(deltaRead / elapsedSeconds);
                writeRate = (ulong)(deltaWrite / elapsedSeconds);
            }
        }

        slot.UpdateBaseline(now, sample.Value);
        slot.Accumulate(cpuPercent, sample.Value.WorkingSetBytes, sample.Value.PrivateBytes, readRate, writeRate);

        if (forceReport || now - slot.LastReportTimeUtc >= _reportInterval)
        {
            var report = slot.BuildAndResetReport(now);
            PublishReport(report);
        }

        return true;
    }

    private void PublishReport(ProcessPerformanceReport report)
    {
        _telemetry?.Event(TelemetryEvents.GamePerformanceMonitorReport, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["appcode"] = report.AppCode,
            ["role"] = report.IsGameProcess ? "game" : "launcher",
            ["pid"] = report.ProcessId.ToString(CultureInfo.InvariantCulture),
            ["alive"] = report.IsAlive ? "1" : "0",
            ["cpu_pct"] = report.CpuPercent.ToString("F2", CultureInfo.InvariantCulture),
            ["ws_mb"] = (report.WorkingSetBytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture),
            ["private_mb"] = (report.PrivateBytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture),
            ["io_read_bps"] = report.IoReadBytesPerSec.ToString(CultureInfo.InvariantCulture),
            ["io_write_bps"] = report.IoWriteBytesPerSec.ToString(CultureInfo.InvariantCulture),
        });

        _reports.OnNext(report);
    }

    private static unsafe ProcessCounterSnapshot? TryReadProcessCounters(int processId)
    {
        var handle = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)processId);
        if (handle.IsNull) return null;

        try
        {
            if (PInvoke.GetExitCodeProcess(handle, out var exitCode) && exitCode != StillActiveExitCode)
                return null;

            ulong cpuTicks = 0;
            if (PInvoke.GetProcessTimes(handle, out _, out _, out var kernelTime, out var userTime))
            {
                var k = ((ulong)(uint)kernelTime.dwHighDateTime << 32) | (uint)kernelTime.dwLowDateTime;
                var u = ((ulong)(uint)userTime.dwHighDateTime << 32) | (uint)userTime.dwLowDateTime;
                cpuTicks = k + u;
            }

            ulong workingSet = 0;
            ulong privateBytes = 0;
            var mem = new PROCESS_MEMORY_COUNTERS_EX { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>() };
            if (PInvoke.GetProcessMemoryInfo(handle, (PROCESS_MEMORY_COUNTERS*)&mem, mem.cb))
            {
                workingSet = mem.WorkingSetSize;
                privateBytes = mem.PrivateUsage;
            }

            ulong ioRead = 0;
            ulong ioWrite = 0;
            if (PInvoke.GetProcessIoCounters(handle, out var io))
            {
                ioRead = io.ReadTransferCount;
                ioWrite = io.WriteTransferCount;
            }

            return new ProcessCounterSnapshot(cpuTicks, workingSet, privateBytes, ioRead, ioWrite);
        }
        finally
        {
            PInvoke.CloseHandle(handle);
        }
    }

    private void EnsureTimerRunningLocked()
    {
        try { _timer.Change(_sampleInterval, _sampleInterval); }
        catch (ObjectDisposedException) { }
    }

    private void StopTimerLocked()
    {
        try { _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _launcherSlot = null;
            _gameSlot = null;
        }

        _timer.Dispose();
        _reports.OnCompleted();
    }

    private readonly record struct ProcessCounterSnapshot(
        ulong TotalCpuTicks,
        ulong WorkingSetBytes,
        ulong PrivateBytes,
        ulong IoReadBytes,
        ulong IoWriteBytes);

    private sealed class TrackedSlot(string appCode, int processId, bool isGameProcess)
    {
        public string AppCode { get; } = appCode;
        public int ProcessId { get; } = processId;
        public bool IsGameProcess { get; } = isGameProcess;

        public bool HasBaseline { get; private set; }
        public DateTimeOffset LastSampleTimeUtc { get; private set; }
        public DateTimeOffset LastReportTimeUtc { get; private set; } = DateTimeOffset.UtcNow;
        public ulong LastTotalCpuTicks { get; private set; }
        public ulong LastIoReadBytes { get; private set; }
        public ulong LastIoWriteBytes { get; private set; }

        private int _sampleCount;
        private double _cpuSum;
        private ulong _maxWorkingSet;
        private ulong _maxPrivateBytes;
        private ulong _ioReadSum;
        private ulong _ioWriteSum;

        public void UpdateBaseline(DateTimeOffset timeUtc, ProcessCounterSnapshot snapshot)
        {
            HasBaseline = true;
            LastSampleTimeUtc = timeUtc;
            LastTotalCpuTicks = snapshot.TotalCpuTicks;
            LastIoReadBytes = snapshot.IoReadBytes;
            LastIoWriteBytes = snapshot.IoWriteBytes;
        }

        public void Accumulate(double cpuPct, ulong workingSet, ulong privateBytes, ulong ioReadBps, ulong ioWriteBps)
        {
            _sampleCount++;
            _cpuSum += cpuPct;
            if (workingSet > _maxWorkingSet) _maxWorkingSet = workingSet;
            if (privateBytes > _maxPrivateBytes) _maxPrivateBytes = privateBytes;
            _ioReadSum += ioReadBps;
            _ioWriteSum += ioWriteBps;
        }

        public ProcessPerformanceReport BuildAndResetReport(DateTimeOffset nowUtc)
        {
            var count = Math.Max(1, _sampleCount);
            var report = new ProcessPerformanceReport
            {
                AppCode = AppCode,
                ProcessId = ProcessId,
                IsGameProcess = IsGameProcess,
                IsAlive = true,
                CpuPercent = _cpuSum / count,
                WorkingSetBytes = _maxWorkingSet,
                PrivateBytes = _maxPrivateBytes,
                IoReadBytesPerSec = _ioReadSum / (ulong)count,
                IoWriteBytesPerSec = _ioWriteSum / (ulong)count,
                TimestampUtc = nowUtc,
            };

            _sampleCount = 0;
            _cpuSum = 0;
            _maxWorkingSet = 0;
            _maxPrivateBytes = 0;
            _ioReadSum = 0;
            _ioWriteSum = 0;
            LastReportTimeUtc = nowUtc;
            return report;
        }
    }
}
