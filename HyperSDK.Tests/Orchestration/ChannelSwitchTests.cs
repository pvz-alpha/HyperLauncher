using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ReactiveUI.Primitives.Signals;
using Xunit;

namespace HyperSDK.Tests.Orchestration;

public sealed class ChannelSwitchTests
{
    [Fact]
    public void SupportedChannelsMatchProductionRequestValues()
    {
        Assert.Equal(("1", "1", "abYeZZ16BPluCFyT"),
            (GameChannel.Official.Channel, GameChannel.Official.SubChannel, GameChannel.Official.LauncherAppCode));
        Assert.Equal(("2", "2", "Ae1Pa3Oi2PRHpLAP"),
            (GameChannel.Bilibili.Channel, GameChannel.Bilibili.SubChannel, GameChannel.Bilibili.LauncherAppCode));
        Assert.Same(GameChannel.Bilibili, GameChannel.Find("2", "2"));
        Assert.Null(GameChannel.Find("9", "9"));
    }

    [Fact]
    public void SupportedChannelsAreExplicitAndUnknownValuesAreNotTargets()
    {
        Assert.Equal(
            new[] { "GzD1CpaWgmSq1wew", "6LL0KJuqHBVz33WK", "Vp2jukCCSUGztqli" },
            KnownGames.All.Select(game => game.AppCode));
        Assert.Equal([GameChannel.Official, GameChannel.Bilibili], GameChannel.Supported);
        Assert.Equal("official", GameChannel.CreateDetected("1", "1").Id);
        Assert.StartsWith("channel:9/sub:9/launcher:", GameChannel.CreateDetected("9", "9").Id);
    }

    [Fact]
    public async Task UpdatePlanReplacesTargetDifferencesAndRemovesOnlyKnownObsoleteFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-ChannelTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "shared.bin"), "old");
            await File.WriteAllTextAsync(Path.Combine(root, "obsolete.bin"), "obsolete");
            await File.WriteAllTextAsync(Path.Combine(root, "user-modified.bin"), "keep");

            var baseManifest = ManifestParser.FromFiles(
            [
                Entry("shared.bin", "old"),
                Entry("obsolete.bin", "obsolete"),
            ]);
            var targetManifest = ManifestParser.FromFiles(
            [
                Entry("shared.bin", "new"),
                Entry("new.bin", "new file"),
            ]);

            var installer = new GameInstaller(new LocalFileDownloader());
            var plan = await installer.PlanUpdateAsync(new UpdateRequest
            {
                InstallRoot = root,
                TargetManifest = targetManifest,
                TargetVersion = "76.0.0",
                FileUrlPrefix = new Uri("https://example.test/files/"),
                BaseManifest = baseManifest,
                RemoveObsoleteFiles = true,
            });

            Assert.Equal(2, plan.DownloadCount);
            Assert.Equal(1, plan.RemoveCount);
            Assert.Contains(plan.Files, item => item.Action == FileAction.Remove && item.File.Path == "obsolete.bin");
            Assert.DoesNotContain(plan.Files, item => item.File.Path == "user-modified.bin");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void ManifestDeltaUsesOnlyRemoteMetadataAndDoesNotInspectDisk()
    {
        var baseManifest = ManifestParser.FromFiles(
        [
            Entry("same.bin", "same"),
            Entry("changed.bin", "old"),
            Entry("stale.bin", "stale"),
        ]);
        var targetManifest = ManifestParser.FromFiles(
        [
            Entry("same.bin", "same"),
            Entry("changed.bin", "new"),
            Entry("new.bin", "new file"),
        ]);

        var installer = new GameInstaller(new LocalFileDownloader());
        var plan = installer.PlanManifestDelta(baseManifest, targetManifest);

        Assert.Equal(1, plan.SkipCount);
        Assert.Equal(2, plan.DownloadCount);
        Assert.Equal(1, plan.RemoveCount);
        Assert.Equal(FileAction.Skip, plan.Files.Single(item => item.File.Path == "same.bin").Action);
        Assert.Equal(FileAction.Download, plan.Files.Single(item => item.File.Path == "changed.bin").Action);
        Assert.Equal(FileAction.Download, plan.Files.Single(item => item.File.Path == "new.bin").Action);
        Assert.Equal(FileAction.Remove, plan.Files.Single(item => item.File.Path == "stale.bin").Action);
    }

    [Fact]
    public void MissingManifestAncestorsAreResolvedWithoutDirectoryExceptions()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-ChannelTests", Guid.NewGuid().ToString("N"));

        try
        {
            var resolved = PathSafety.TryResolve(
                root,
                "StreamingAssets/aa/bb/shared.bin",
                out var full,
                out _,
                out var rejection);

            Assert.True(resolved);
            Assert.Equal(PathRejection.None, rejection);
            Assert.EndsWith(
                Path.Combine("StreamingAssets", "aa", "bb", "shared.bin"),
                full,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task InstalledBilibiliConfigSelectsBilibiliRequestContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-ChannelTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, GameConfigReader.FileName), EncryptConfig(
                "[Game]\nappcode=GzD1CpaWgmSq1wew\nchannel=2\nsub_channel=2\nversion=76.0.0\n"));

            var game = new InstalledGame { AppCode = "GzD1CpaWgmSq1wew", InstallPath = root, Version = "76.0.0" };
            var registry = new StubRegistry(game);
            var handler = new CaptureHandler();
            using var http = new HttpClient(handler);
            var resolver = new LiveGameContentResolver(
                http,
                registry: registry,
                bootstrap: new BootstrapContext { AppCode = GameChannel.Official.LauncherAppCode });
            resolver.MapAppCode("GzD1CpaWgmSq1wew", "GzD1CpaWgmSq1wew");

            var version = await resolver.GetLatestAsync("GzD1CpaWgmSq1wew");

            Assert.NotNull(version);
            using var body = JsonDocument.Parse(handler.LastBody);
            var request = body.RootElement
                .GetProperty("proxy_reqs")[0]
                .GetProperty("get_latest_game_req");
            Assert.Equal("2", request.GetProperty("channel").GetString());
            Assert.Equal("2", request.GetProperty("sub_channel").GetString());
            Assert.Equal(GameChannel.Bilibili.LauncherAppCode,
                request.GetProperty("launcher_appcode").GetString());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task CurrentChannelReadsConfigWithoutRemoteDiscovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-ChannelTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, GameConfigReader.FileName), EncryptConfig(
                "[Game]\nappcode=GzD1CpaWgmSq1wew\nchannel=2\nsub_channel=2\nversion=76.0.0\n"));

            var registry = new StubRegistry(new InstalledGame { AppCode = "GzD1CpaWgmSq1wew", InstallPath = root });
            using var http = new HttpClient(new ThrowingHandler());
            using var host = new DownloadHost(new OrchestrationOptions { HttpClient = http });
            using var service = new ChannelSwitchService(
                http,
                registry,
                host,
                new BootstrapContext());

            var current = await service.GetCurrentAsync("GzD1CpaWgmSq1wew");

            Assert.Same(GameChannel.Bilibili, current);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task AvailableChannelsUseOnlyBuiltInDefinitions()
    {
        using var http = new HttpClient(new ThrowingHandler());
        using var host = new DownloadHost(new OrchestrationOptions { HttpClient = http });
        using var service = new ChannelSwitchService(
            http,
            new StubRegistry(new InstalledGame { AppCode = "GzD1CpaWgmSq1wew", InstallPath = "C:\\Games\\arknights" }),
            host,
            new BootstrapContext());

        var channels = await service.GetAvailableChannelsAsync("GzD1CpaWgmSq1wew");

        Assert.Equal([GameChannel.Official, GameChannel.Bilibili], channels);
    }

    private static ManifestFile Entry(string path, string value) => new()
    {
        Path = path,
        Size = Encoding.UTF8.GetByteCount(value),
        Md5 = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value))),
    };

    private static byte[] EncryptConfig(string text)
    {
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("c0f30e1ce763bbc21cc355a34303ac50399444bff68c4a22af398c0a166ee143");
        return aes.EncryptCbc(
            Encoding.UTF8.GetBytes(text),
            Convert.FromHexString("33467861192750649501937264608400"),
            PaddingMode.PKCS7);
    }

    private sealed class StubRegistry(InstalledGame game) : IGameRegistry
    {
        private readonly StateSignal<IReadOnlyList<InstalledGame>> _installed = new([game]);

        public IObservable<IReadOnlyList<InstalledGame>> Installed => _installed;
        public IReadOnlyList<InstalledGame> Current => _installed.Value;
        public InstalledGame? Find(string appCode) =>
            string.Equals(appCode, game.AppCode, StringComparison.Ordinal) ? game : null;
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RegisterAsync(InstalledGame value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"proxy_rsps\":[{\"kind\":\"get_latest_game\",\"get_latest_game_rsp\":{\"version\":\"76.0.0\",\"pkg\":{\"file_path\":\"https://cdn.example.test/arknights/\",\"game_files_md5\":\"00000000000000000000000000000000\"}}}]}"),
            };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new Xunit.Sdk.XunitException($"Unexpected network request: {request.RequestUri}");
    }
}
