using System.Diagnostics;
using System.Reactive.Subjects;

namespace HyperSDK.Orchestration;

internal sealed class ThrottledPublisher<T> : IDisposable
{
    private readonly BehaviorSubject<T> _subject;
    private readonly long _intervalTicks;
    private readonly Timer _timer;
    private readonly Lock _gate = new();

    private T _pending;
    private bool _hasPending;
    private bool _scheduled;
    private long _lastEmit;
    private bool _disposed;

    public ThrottledPublisher(T initial, TimeSpan interval)
    {
        _subject = new BehaviorSubject<T>(initial);
        _pending = initial;
        _intervalTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public IObservable<T> Observable => _subject;

    public T Value => _subject.Value;

    public void Post(T value)
    {
        var emit = false;

        lock (_gate)
        {
            if (_disposed) return;

            _pending = value;
            _hasPending = true;

            var now = Stopwatch.GetTimestamp();
            var elapsed = now - _lastEmit;

            if (elapsed >= _intervalTicks)
            {
                _lastEmit = now;
                _hasPending = false;
                emit = true;
            }
            else if (!_scheduled)
            {
                _scheduled = true;
                var wait = TimeSpan.FromSeconds((double)(_intervalTicks - elapsed) / Stopwatch.Frequency);
                _timer.Change(wait, Timeout.InfiniteTimeSpan);
            }
        }

        if (emit) _subject.OnNext(value);
    }

    public void PostNow(T value)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pending = value;
            _hasPending = false;
            _lastEmit = Stopwatch.GetTimestamp();
        }

        _subject.OnNext(value);
    }

    private void Flush()
    {
        T value;

        lock (_gate)
        {
            _scheduled = false;
            if (_disposed || !_hasPending) return;

            value = _pending;
            _hasPending = false;
            _lastEmit = Stopwatch.GetTimestamp();
        }

        _subject.OnNext(value);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer.Dispose();
        _subject.Dispose();
    }
}
