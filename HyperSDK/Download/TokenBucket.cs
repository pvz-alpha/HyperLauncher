using System.Diagnostics;

namespace HyperSDK.Download;

public sealed class TokenBucket
{

    private static readonly long RefillTicks = Stopwatch.Frequency;

    private const int MinimumGrant = 16 * 1024;

    private readonly Lock _gate = new();
    private long _bytesPerSecond;
    private long _available;
    private long _lastRefill = Stopwatch.GetTimestamp();

    public TokenBucket(long bytesPerSecond = 0) => SetLimit(bytesPerSecond);

    public long BytesPerSecond
    {
        get { lock (_gate) return _bytesPerSecond; }
    }

    public void SetLimit(long bytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesPerSecond);
        lock (_gate)
        {
            if (_bytesPerSecond == bytesPerSecond) return;

            _bytesPerSecond = bytesPerSecond;
            _available = Math.Min(_available, bytesPerSecond);
            if (bytesPerSecond > 0 && _available == 0) _available = bytesPerSecond;
            _lastRefill = Stopwatch.GetTimestamp();
        }
    }

    public async ValueTask<int> AcquireAtMostAsync(int wanted, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(wanted, 1);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            TimeSpan wait;
            lock (_gate)
            {
                if (_bytesPerSecond <= 0) return wanted;

                Refill();

                var floor = Math.Min(MinimumGrant, _bytesPerSecond);
                if (_available >= floor)
                {
                    var granted = (int)Math.Min(wanted, _available);
                    _available -= granted;
                    return granted;
                }

                var elapsed = Stopwatch.GetTimestamp() - _lastRefill;
                var remaining = Math.Max(RefillTicks - elapsed, 0);
                wait = TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency);
            }

            await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, ct).ConfigureAwait(false);
        }
    }

    public void Return(int bytes)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            if (_bytesPerSecond <= 0) return;
            _available = Math.Min(_bytesPerSecond, _available + bytes);
        }
    }

    private void Refill()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = now - _lastRefill;
        if (elapsed < RefillTicks) return;

        var periods = elapsed / RefillTicks;
        var credit = _bytesPerSecond * Math.Min(periods, 2);
        _available = Math.Min(_bytesPerSecond, _available + credit);
        _lastRefill += periods * RefillTicks;
    }
}
