using System.Net;
using System.Security.Cryptography;
using System.Text;
using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ReactiveUI.Primitives.Signals;
using Xunit;

namespace HyperSDK.Tests.Orchestration;

public sealed class PreDownloadServiceTests
{
    [Fact]
    public async Task OfficialPreDownloadCachesEncryptedVolumeWithoutExtractingIt()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "HyperLauncher-PreDownloadTests", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(workspace, "Hypergryph Launcher", "games", "Endfield Game");
        var bytes = "encrypted-volume-without-published-password"u8.ToArray();
        var md5 = Convert.ToHexStringLower(MD5.HashData(bytes));
        var game = new Game { AppCode = "endfield", GameName = "Endfield", IsGame = true };

        Directory.CreateDirectory(root);
        const string appCode = "6LL0KJuqHBVz33WK";
        var uuid = GameConfigReader.DeriveUuid(appCode, "1", "cn")!;
        await File.WriteAllBytesAsync(Path.Combine(root, GameConfigReader.FileName),
            ManifestCrypto.Encrypt(Encoding.UTF8.GetBytes(
                $"[Game]\nappcode={appCode}\nchannel=1\nsub_channel=1\nregion=cn\nversion=1.4.4\n")));
        using var selection = new SelectionProbe(game);
        using var registry = new RegistryProbe(new InstalledGame
        {
            AppCode = game.AppCode,
            InstallPath = root,
            Version = "1.4.4",
        });
        var resolver = new StaticGameContentResolver().Add(
            new GameVersionInfo
            {
                AppCode = game.AppCode,
                Version = "1.5.3",
                FileUrlPrefix = new Uri("https://cdn.example.invalid/files/"),
                TotalBytes = bytes.Length,
                IsPreDownload = true,
                OfficialPreDownload = new OfficialPreDownloadPackage
                {
                    SourceVersion = "1.4.4",
                    TargetVersion = "1.5.3",
                    Parts =
                    [
                        new OfficialArchivePart
                        {
                            Url = new Uri("https://cdn.example.invalid/update.zip.001"),
                            FileName = "update.zip.001",
                            Size = bytes.Length,
                            Md5 = md5,
                        },
                    ],
                },
            },
            ManifestParser.FromFiles([]));
        using var http = new HttpClient(new VolumeHandler(bytes));
        using var host = new DownloadHost(new OrchestrationOptions
        {
            HttpClient = http,
            Download = new DownloadEngineOptions
            {
                MaxConcurrentFiles = 1,
                FreeSpaceMarginBytes = 0,
                MaxAttemptsPerFile = 1,
            },
        });
        using var service = new PreDownloadService(selection, registry, host, resolver);

        try
        {
            await service.RefreshAsync(game.AppCode);
            Assert.Equal(PreDownloadState.DownloadGame, service.CurrentState);

            await service.InvokeAsync();
            await service.LastOperation.WaitAsync(TimeSpan.FromSeconds(10));

            var staging = Path.Combine(root, "launcher_tmp", uuid);
            var volume = Path.Combine(staging, "preload", "update.zip.001.tmp");
            Assert.Equal(bytes, await File.ReadAllBytesAsync(volume));
            Assert.False(Directory.Exists(Path.Combine(staging, "decompress")));

            await service.RefreshAsync(game.AppCode);
            Assert.Equal(PreDownloadState.PreDownloadFinish, service.CurrentState);

            var cache = new DownloadCacheService(registry, owners: [service]);
            Assert.True(await cache.MeasureAsync() >= bytes.Length);
            Assert.True(await cache.ClearAsync() >= bytes.Length);
            Assert.False(File.Exists(volume));
            Assert.Equal(PreDownloadState.DownloadGame, service.CurrentState);
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class VolumeHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
                RequestMessage = request,
            };
            response.Content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class SelectionProbe(Game game) : IGameSelectionService, IDisposable
    {
        private readonly StateSignal<Game?> _current = new(game);

        public IObservable<Game?> Current => _current;
        public Game? CurrentGame => _current.Value;
        public Task SelectAsync(string appCode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReorderAsync(IReadOnlyList<string> appCodesInOrder, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public void Dispose() => _current.Dispose();
    }

    private sealed class RegistryProbe(InstalledGame game) : IGameRegistry, IDisposable
    {
        private readonly StateSignal<IReadOnlyList<InstalledGame>> _installed = new([game]);

        public IObservable<IReadOnlyList<InstalledGame>> Installed => _installed;
        public IReadOnlyList<InstalledGame> Current => _installed.Value;
        public InstalledGame? Find(string appCode) =>
            string.Equals(appCode, game.AppCode, StringComparison.Ordinal) ? game : null;
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RegisterAsync(InstalledGame value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() => _installed.Dispose();
    }
}
