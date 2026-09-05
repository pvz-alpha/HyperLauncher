using System.Net;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using Xunit;

namespace HyperSDK.Tests.Orchestration;

public sealed class DownloadHostSettingsTests
{
    [Fact]
    public void DefaultInstallRootIsGamesBesideLauncher()
    {
        var expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Games"));

        Assert.Equal(expected, InstallLocations.DefaultParentRoot);
        Assert.Equal(expected, InstallLocations.ParentRoot());
    }

    [Fact]
    public void LauncherSettingsConfigureNewAndRunningTransfers()
    {
        using var host = new DownloadHost(new OrchestrationOptions
        {
            Download = new DownloadEngineOptions { MaxConcurrentFiles = 3 },
            Installer = new InstallerOptions { DownloadConcurrency = 2 },
        });
        using var engine = host.CreateEngine();
        using var downloader = host.CreateFileDownloader(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        host.ApplySettings(new LauncherSettings
        {
            MaxParallelDownloads = 12,
            DownloadSpeedLimit = 32L * 1024 * 1024,
        });

        Assert.Equal(12, host.MaxParallelDownloads);
        Assert.Equal(12, host.CreateInstallerOptions().DownloadConcurrency);
        Assert.Equal(32L * 1024 * 1024, host.SpeedLimitBytesPerSecond);
        Assert.Equal(host.SpeedLimitBytesPerSecond, engine.SpeedLimitBytesPerSecond);
        Assert.Equal(host.SpeedLimitBytesPerSecond, downloader.SpeedLimitBytesPerSecond);
        Assert.Same(host.TransferBudget, engine.TransferBudget);
        Assert.Same(host.TransferBudget, downloader.TransferBudget);
    }

    [Fact]
    public async Task BoundSettingsContinueToUpdateHost()
    {
        using var settings = new SettingsProbe(new LauncherSettings
        {
            MaxParallelDownloads = 4,
            DownloadSpeedLimit = 1024,
        });
        using var host = new DownloadHost();

        host.BindSettings(settings);
        Assert.Equal(4, host.MaxParallelDownloads);
        Assert.Equal(1024, host.SpeedLimitBytesPerSecond);

        await settings.UpdateLauncherAsync(current => current with
        {
            MaxParallelDownloads = 10,
            DownloadSpeedLimit = 2048,
        });

        Assert.Equal(10, host.MaxParallelDownloads);
        Assert.Equal(2048, host.SpeedLimitBytesPerSecond);
    }

    [Fact]
    public async Task NonReplayingSettingsApplySnapshotAndFirstChange()
    {
        using var settings = new NonReplayingSettingsProbe(new LauncherSettings
        {
            MaxParallelDownloads = 4,
            DownloadSpeedLimit = 1024,
        });
        using var host = new DownloadHost();

        host.BindSettings(settings);
        Assert.Equal(4, host.MaxParallelDownloads);
        Assert.Equal(1024, host.SpeedLimitBytesPerSecond);

        await settings.UpdateLauncherAsync(current => current with
        {
            MaxParallelDownloads = 9,
            DownloadSpeedLimit = 4096,
        });

        Assert.Equal(9, host.MaxParallelDownloads);
        Assert.Equal(4096, host.SpeedLimitBytesPerSecond);
    }

    [Fact]
    public async Task HostCreatedTasksShareGlobalConcurrencyBudget()
    {
        using var settings = new SettingsProbe(new LauncherSettings
        {
            MaxParallelDownloads = 2,
            DownloadSpeedLimit = 32L * 1024,
        });
        using var host = new DownloadHost();
        host.BindSettings(settings);
        using var firstEngine = host.CreateEngine();
        using var secondEngine = host.CreateEngine();
        using var downloader = host.CreateFileDownloader(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        var first = await firstEngine.TransferBudget!.AcquireTransferSlotAsync(CancellationToken.None);
        var second = await downloader.TransferBudget.AcquireTransferSlotAsync(CancellationToken.None);
        var thirdTask = secondEngine.TransferBudget!.AcquireTransferSlotAsync(CancellationToken.None).AsTask();

        Assert.False(thirdTask.IsCompleted);

        await settings.UpdateLauncherAsync(current => current with { Language = "en-US" });
        await Task.Delay(20);
        Assert.False(thirdTask.IsCompleted);

        await settings.UpdateLauncherAsync(current => current with { MaxParallelDownloads = 3 });
        using var third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(1));

        await settings.UpdateLauncherAsync(current => current with { MaxParallelDownloads = 1 });
        var fourthTask = firstEngine.TransferBudget!.AcquireTransferSlotAsync(CancellationToken.None).AsTask();
        first.Dispose();
        second.Dispose();
        await Task.Delay(20);
        Assert.False(fourthTask.IsCompleted);

        third.Dispose();
        using var fourth = await fourthTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task UnrelatedSettingsChangeDoesNotRefillSharedSpeedBudget()
    {
        const long speedLimit = 32L * 1024;
        using var settings = new SettingsProbe(new LauncherSettings
        {
            MaxParallelDownloads = 2,
            DownloadSpeedLimit = speedLimit,
        });
        using var host = new DownloadHost();
        host.BindSettings(settings);
        using var firstEngine = host.CreateEngine();
        using var secondEngine = host.CreateEngine();
        using var downloader = host.CreateFileDownloader(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        Assert.Same(firstEngine.TransferBudget, secondEngine.TransferBudget);
        Assert.Same(firstEngine.TransferBudget, downloader.TransferBudget);
        Assert.Equal(16 * 1024, await firstEngine.TransferBudget!.AcquireBytesAsync(16 * 1024, CancellationToken.None));
        Assert.Equal(16 * 1024, await downloader.TransferBudget.AcquireBytesAsync(16 * 1024, CancellationToken.None));

        await settings.UpdateLauncherAsync(current => current with { Language = "en-US" });

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => secondEngine.TransferBudget!.AcquireBytesAsync(1, timeout.Token).AsTask());
    }

    [Fact]
    public async Task RealEngineAndFileDownloaderShareConcurrencyLimit()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-DownloadHostTests", Guid.NewGuid().ToString("N"));
        var handler = new BlockingHandler();
        using var http = new HttpClient(handler);
        using var host = new DownloadHost(new OrchestrationOptions
        {
            HttpClient = http,
            Download = new DownloadEngineOptions
            {
                ExistingFilePolicy = ExistingFilePolicy.SizeOnly,
                VerifyAfterDownload = false,
                PersistItemList = false,
                FreeSpaceMarginBytes = 0,
            },
        });
        host.ApplySettings(new LauncherSettings { MaxParallelDownloads = 1 });
        using var engine = host.CreateEngine();
        using var downloader = host.CreateFileDownloader(Path.Combine(root, "transfers"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            var engineTask = engine.RunAsync(new DownloadSession
            {
                SessionId = "engine",
                InstallRoot = Path.Combine(root, "engine"),
                StateDirectory = Path.Combine(root, "engine-state"),
                Items =
                [
                    new DownloadItem
                    {
                        RelativePath = "engine.bin",
                        Url = new Uri("https://example.invalid/engine.bin"),
                        Size = 1,
                    },
                ],
            }, ct: timeout.Token);

            await handler.WaitForRequestCountAsync(1, timeout.Token);

            var fileTask = downloader.DownloadAsync(new FileDownloadRequest
            {
                Source = new Uri("https://example.invalid/file.bin"),
                DestinationPath = Path.Combine(root, "file", "file.bin"),
                ExpectedSize = 1,
            }, null, timeout.Token);

            await Task.Delay(50, timeout.Token);
            Assert.Equal(1, handler.RequestCount);

            handler.ReleaseOne();
            await handler.WaitForRequestCountAsync(2, timeout.Token);
            handler.ReleaseOne();

            Assert.Equal(DownloadOutcome.Completed, (await engineTask).Outcome);
            Assert.Equal(1, (await fileTask).Size);
            Assert.Equal(1, handler.MaxConcurrentRequests);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(8, 8)]
    [InlineData(99, 16)]
    public void ParallelDownloadSettingIsClamped(int configured, int expected)
    {
        using var host = new DownloadHost();

        host.ApplySettings(new LauncherSettings { MaxParallelDownloads = configured });

        Assert.Equal(expected, host.MaxParallelDownloads);
        Assert.Equal(expected, host.CreateInstallerOptions().DownloadConcurrency);
    }

    private sealed class SettingsProbe(LauncherSettings initial) : ISettingsService, IDisposable
    {
        private readonly StateSignal<LauncherSettings> _launcher = new(initial);
        private readonly Signal<GameSettings> _games = new();

        public LauncherSettings Launcher => _launcher.Value;

        public IObservable<LauncherSettings> LauncherChanged => _launcher;

        public IObservable<GameSettings> GameChanged => _games;

        public Task UpdateLauncherAsync(
            Func<LauncherSettings, LauncherSettings> mutate,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _launcher.OnNext(mutate(_launcher.Value));
            return Task.CompletedTask;
        }

        public GameSettings GetGame(string appCode) => new() { AppCode = appCode };

        public Task UpdateGameAsync(
            string appCode,
            Func<GameSettings, GameSettings> mutate,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _games.OnNext(mutate(GetGame(appCode)));
            return Task.CompletedTask;
        }

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
            _launcher.Dispose();
            _games.Dispose();
        }
    }

    private sealed class NonReplayingSettingsProbe(LauncherSettings initial) : ISettingsService, IDisposable
    {
        private readonly Signal<LauncherSettings> _launcher = new();
        private readonly Signal<GameSettings> _games = new();
        private LauncherSettings _current = initial;

        public LauncherSettings Launcher => _current;

        public IObservable<LauncherSettings> LauncherChanged => _launcher;

        public IObservable<GameSettings> GameChanged => _games;

        public Task UpdateLauncherAsync(
            Func<LauncherSettings, LauncherSettings> mutate,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _current = mutate(_current);
            _launcher.OnNext(_current);
            return Task.CompletedTask;
        }

        public GameSettings GetGame(string appCode) => new() { AppCode = appCode };

        public Task UpdateGameAsync(
            string appCode,
            Func<GameSettings, GameSettings> mutate,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _games.OnNext(mutate(GetGame(appCode)));
            return Task.CompletedTask;
        }

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
            _launcher.Dispose();
            _games.Dispose();
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _releases = new(0);
        private TaskCompletionSource _changed = CreateSignal();
        private int _requestCount;
        private int _activeRequests;
        private int _maxConcurrentRequests;

        public int RequestCount
        {
            get
            {
                lock (_gate) return _requestCount;
            }
        }

        public int MaxConcurrentRequests
        {
            get
            {
                lock (_gate) return _maxConcurrentRequests;
            }
        }

        public void ReleaseOne() => _releases.Release();

        public async Task WaitForRequestCountAsync(int expected, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (_requestCount >= expected) return;
                    changed = _changed.Task;
                }

                await changed.WaitAsync(cancellationToken);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _requestCount++;
                _activeRequests++;
                _maxConcurrentRequests = Math.Max(_maxConcurrentRequests, _activeRequests);
                SignalChanged();
            }

            try
            {
                await _releases.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x42]),
                    RequestMessage = request,
                };
            }
            finally
            {
                lock (_gate) _activeRequests--;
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
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

}
