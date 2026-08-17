namespace HyperSDK.Download;

internal sealed class DownloadTransferBudget
{
    private readonly AdjustableConcurrencyLimiter _concurrency;
    private readonly TokenBucket _speed;

    public DownloadTransferBudget(int maxParallelDownloads, long speedLimitBytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelDownloads, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(speedLimitBytesPerSecond);

        _concurrency = new AdjustableConcurrencyLimiter(maxParallelDownloads);
        _speed = new TokenBucket(speedLimitBytesPerSecond);
    }

    public int MaxParallelDownloads
    {
        get => _concurrency.Limit;
        set => _concurrency.Limit = value;
    }

    public long SpeedLimitBytesPerSecond
    {
        get => _speed.BytesPerSecond;
        set => _speed.SetLimit(value);
    }

    public ValueTask<IDisposable> AcquireTransferSlotAsync(CancellationToken cancellationToken) =>
        _concurrency.AcquireAsync(cancellationToken);

    public ValueTask<int> AcquireBytesAsync(int wanted, CancellationToken cancellationToken) =>
        _speed.AcquireAtMostAsync(wanted, cancellationToken);

    public void ReturnBytes(int bytes) => _speed.Return(bytes);
}

internal sealed class AdjustableConcurrencyLimiter
{
    private readonly Lock _gate = new();
    private TaskCompletionSource _changed = CreateSignal();
    private int _limit;
    private int _active;

    public AdjustableConcurrencyLimiter(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        _limit = limit;
    }

    public int Limit
    {
        get
        {
            lock (_gate) return _limit;
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);

            lock (_gate)
            {
                if (_limit == value) return;
                _limit = value;
                SignalChanged();
            }
        }
    }

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_active < _limit)
                {
                    _active++;
                    return new Lease(this);
                }

                changed = _changed.Task;
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            if (_active <= 0) throw new InvalidOperationException("No active download slot can be released.");
            _active--;
            SignalChanged();
        }
    }

    private void SignalChanged()
    {
        var previous = _changed;
        _changed = CreateSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Lease(AdjustableConcurrencyLimiter owner) : IDisposable
    {
        private AdjustableConcurrencyLimiter? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
