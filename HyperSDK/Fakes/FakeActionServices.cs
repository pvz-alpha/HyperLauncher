using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Fakes;

public sealed class FakeGameActionService : IGameActionService, IDisposable
{
    private readonly StateSignal<MainButtonPresentation> _presentation;
    private readonly StateSignal<DownloadState?> _progress = new(null);
    private readonly Lock _gate = new();

    private CancellationTokenSource? _run;
    private long _value;
    private const long Total = 32_212_254_720;

    public FakeGameActionService()
    {
        _presentation = new StateSignal<MainButtonPresentation>(new MainButtonPresentation
        {
            AppCode = FakeData.EndfieldAppCode,
            State = MainButtonState.DownloadGame,
            TextNormal = "下载游戏",
            Tooltip = "下载并安装游戏",
        });
    }

    public IObservable<MainButtonPresentation> Presentation => _presentation;

    public IObservable<DownloadState?> Progress => _progress;

    public bool CanStartIntegrityCheck(string appCode) => false;

    public Task<bool> StartIntegrityCheckAsync(string appCode, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task InvokeAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_run is not null) return Task.CompletedTask;
            _run = new CancellationTokenSource();
        }

        Publish(MainButtonState.Downloading, "下载中");
        _ = PumpAsync(_run.Token);
        return Task.CompletedTask;
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        StopPump();
        Publish(MainButtonState.DownloadPaused, "已暂停");
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default) => InvokeAsync(cancellationToken);

    public Task CancelAsync(CancellationToken cancellationToken = default)
    {
        StopPump();
        _value = 0;
        _progress.OnNext(null);
        Publish(MainButtonState.DownloadGame, "下载游戏");
        return Task.CompletedTask;
    }

    public Task UninstallAsync(string appCode, CancellationToken cancellationToken = default) => CancelAsync(cancellationToken);

    private async Task PumpAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && _value < Total)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                _value = Math.Min(Total, _value + 1_073_741_824);

                _progress.OnNext(new DownloadState
                {
                    Step = DownloadPhase.Download,
                    Progress = new DownloadProgress
                    {
                        To = Total,
                        Value = _value,
                        Speed = 4_294_967_296d,
                        RemainingTime = (Total - _value) / 4_294_967_296d,
                    },
                });
            }

            if (!token.IsCancellationRequested)
            {
                _progress.OnNext(null);
                Publish(MainButtonState.StartGame, "开始游戏");
                StopPump();
            }
        }
        catch (OperationCanceledException)
        {

        }
    }

    private void StopPump()
    {
        lock (_gate)
        {
            _run?.Cancel();
            _run?.Dispose();
            _run = null;
        }
    }

    private void Publish(MainButtonState state, string label) =>
        _presentation.OnNext(new MainButtonPresentation
        {
            AppCode = FakeData.EndfieldAppCode,
            State = state,
            TextNormal = label,
        });

    public void Dispose() => StopPump();
}

public sealed class FakePreDownloadService : IPreDownloadService
{
    private readonly StateSignal<PreDownloadPresentation> _presentation = new(new PreDownloadPresentation
    {
        AppCode = FakeData.EndfieldAppCode,
        State = PreDownloadState.None,
    });

    public IObservable<PreDownloadPresentation> Presentation => _presentation;

    public IObservable<DownloadState?> Progress { get; } = Signal.Emit<DownloadState?>(null);

    public Task RefreshAsync(string? appCode = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    public Task InvokeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PauseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class FakeIntegrityService : IIntegrityService
{
    public async Task<IntegrityReport> VerifyAsync(
        string appCode,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const int files = 4_096;
        for (var i = 0; i <= files; i += 256)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new DownloadState
            {
                Step = DownloadPhase.GameCompleteCheck,
                Progress = new DownloadProgress { To = files, Value = i },
            });
            await Task.Delay(60, cancellationToken).ConfigureAwait(false);
        }

        return new IntegrityReport { AppCode = appCode, FilesChecked = files };
    }

    public Task RepairAsync(
        string appCode,
        IntegrityReport report,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default,
        IFileDownloader? downloader = null) => Task.CompletedTask;
}

public sealed class FakeDownloadCacheService : IDownloadCacheService
{
    private long _size = 3_221_225_472;

    public Task<long> MeasureAsync(CancellationToken cancellationToken = default) => Task.FromResult(_size);

    public Task<long> ClearAsync(CancellationToken cancellationToken = default)
    {
        var freed = _size;
        _size = 0;
        return Task.FromResult(freed);
    }

    public Task<bool> ClearGameAsync(string appCode, CancellationToken cancellationToken = default)
    {
        _size = 0;
        return Task.FromResult(true);
    }
}
