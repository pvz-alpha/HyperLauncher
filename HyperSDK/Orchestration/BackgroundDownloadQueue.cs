namespace HyperSDK.Orchestration;

/// <summary>每次只运行一个游戏下载任务。前台请求优先，被让出的任务在后续空位继续。</summary>
internal sealed class BackgroundDownloadQueue
{
    private readonly Lock _gate = new();
    private readonly LinkedList<Request> _waiting = [];
    private Request? _active;

    public async Task RunAsync(
        string appCode, Action suspend, Func<Task<bool>> run, CancellationToken cancellationToken)
    {
        var foreground = true;
        while (true)
        {
            var request = new Request(appCode, suspend, foreground);
            using var registration = cancellationToken.Register(() => request.Ready.TrySetCanceled(cancellationToken));
            Action? suspendActive = null;

            lock (_gate)
            {
                if (foreground)
                {
                    _waiting.AddFirst(request);
                    if (_active is { } active && active.AppCode != appCode)
                        suspendActive = active.Suspend;
                }
                else
                {
                    _waiting.AddLast(request);
                }
                StartNext();
            }

            try
            {
                if (!request.Ready.Task.IsCanceled) suspendActive?.Invoke();
                await request.Ready.Task.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!await run().ConfigureAwait(false)) return;
            }
            finally
            {
                lock (_gate)
                {
                    _waiting.Remove(request);
                    if (ReferenceEquals(_active, request))
                    {
                        _active = null;
                        StartNext();
                    }
                }
            }

            foreground = false;
        }
    }

    private void StartNext()
    {
        while (_active is null && _waiting.First is { } first)
        {
            _waiting.RemoveFirst();
            if (first.Value.Ready.TrySetResult()) _active = first.Value;
        }
    }

    public void YieldIfWaiting(string appCode)
    {
        Action? suspend = null;
        lock (_gate)
        {
            if (_active is { } active && active.AppCode == appCode &&
                _waiting.First?.Value is { Foreground: true } next && next.AppCode != appCode &&
                !next.Ready.Task.IsCanceled)
                suspend = active.Suspend;
        }
        suspend?.Invoke();
    }

    private sealed record Request(string AppCode, Action Suspend, bool Foreground)
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
