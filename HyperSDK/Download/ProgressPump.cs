using System.Diagnostics;
using HyperSDK.Models;

namespace HyperSDK.Download;

public static class DownloadPhaseUnits
{

    public static bool CountsFiles(this DownloadPhase phase) =>
        phase is DownloadPhase.Copy or DownloadPhase.GameCompleteCheck;

    public static bool CountsBytes(this DownloadPhase phase) => !phase.CountsFiles();
}

internal sealed class ProgressPump : IAsyncDisposable
{
    private readonly IProgress<DownloadState>? _sink;
    private readonly DownloadPhase _phase;
    private readonly bool _fakeData;
    private readonly TimeSpan _interval;
    private readonly long[] _sampleTicks;
    private readonly long[] _sampleValues;
    private readonly long[] _sampleBytes;
    private readonly int _windowSlots;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _heartbeat;

    private long _from;
    private long _to;
    private long _value;
    private long _bytes;
    private int _sampleCount;
    private int _sampleHead;

    internal ProgressPump(
        IProgress<DownloadState>? sink,
        DownloadPhase phase,
        long from,
        long to,
        long initialValue,
        long initialBytes,
        DownloadEngineOptions options,
        bool fakeData = false)
    {
        _sink = sink;
        _phase = phase;
        _fakeData = fakeData;
        _interval = options.ProgressInterval;
        _from = from;
        _to = to;
        _value = initialValue;
        _bytes = initialBytes;

        _windowSlots = Math.Max(2, (int)Math.Ceiling(options.SpeedWindow / options.ProgressInterval) + 1);
        _sampleTicks = new long[_windowSlots];
        _sampleValues = new long[_windowSlots];
        _sampleBytes = new long[_windowSlots];

        Push(Stopwatch.GetTimestamp(), _value, _bytes);
        _heartbeat = sink is null ? Task.CompletedTask : Task.Run(HeartbeatAsync);
    }

    internal void Advance(long valueDelta, long byteDelta)
    {
        if (valueDelta != 0) Interlocked.Add(ref _value, valueDelta);
        if (byteDelta != 0) Interlocked.Add(ref _bytes, byteDelta);
    }

    internal void Rewind(long valueDelta) => Interlocked.Add(ref _value, -valueDelta);

    internal void SetTotal(long to) => Interlocked.Exchange(ref _to, to);

    internal DownloadState Snapshot()
    {
        var value = Interlocked.Read(ref _value);
        var bytes = Interlocked.Read(ref _bytes);
        var to = Interlocked.Read(ref _to);
        var now = Stopwatch.GetTimestamp();

        double? speed = null;
        double? remaining = null;

        lock (_sampleTicks)
        {
            if (_sampleCount > 0)
            {
                var oldest = (_sampleHead - _sampleCount + _windowSlots) % _windowSlots;
                var seconds = (double)(now - _sampleTicks[oldest]) / Stopwatch.Frequency;
                if (seconds > 0.05)
                {
                    var bytesPerSecond = (bytes - _sampleBytes[oldest]) / seconds;
                    speed = bytesPerSecond < 0 ? 0 : bytesPerSecond;

                    var unitsPerSecond = (value - _sampleValues[oldest]) / seconds;
                    var left = to - value;
                    remaining = unitsPerSecond > 0 && left > 0 ? left / unitsPerSecond : 0;
                }
            }
        }

        return new DownloadState
        {
            Step = _phase,
            FakeData = _fakeData ? true : null,
            Progress = new DownloadProgress
            {
                From = Interlocked.Read(ref _from),
                To = to,
                Value = value,
                Speed = speed,
                RemainingTime = remaining,
            },
        };
    }

    internal void Publish() => _sink?.Report(Snapshot());

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _heartbeat.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }

    private async Task HeartbeatAsync()
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                Push(Stopwatch.GetTimestamp(), Interlocked.Read(ref _value), Interlocked.Read(ref _bytes));
                _sink?.Report(Snapshot());
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Push(long ticks, long value, long bytes)
    {
        lock (_sampleTicks)
        {
            _sampleTicks[_sampleHead] = ticks;
            _sampleValues[_sampleHead] = value;
            _sampleBytes[_sampleHead] = bytes;
            _sampleHead = (_sampleHead + 1) % _windowSlots;
            if (_sampleCount < _windowSlots) _sampleCount++;
        }
    }
}
