using System.Net;
using System.Security.Cryptography;
using HyperSDK.Download;
using HyperSDK.Orchestration;
using HyperSDK.Install;
using Xunit;

namespace HyperSDK.Tests.Download;

public sealed class DownloadEngineTests
{
    [Fact]
    public async Task UnknownLengthItemStreamsAndVerifiesInsteadOfBeingTreatedAsEmpty()
    {
        using var fixture = new TempFixture();
        var payload = "regular patch archive payload"u8.ToArray();
        using var http = new HttpClient(new StaticHandler(payload));
        using var engine = new DownloadEngine(http, new DownloadEngineOptions
        {
            FreeSpaceMarginBytes = 0,
        });

        var result = await engine.RunAsync(new DownloadSession
        {
            SessionId = "unknown-size",
            InstallRoot = fixture.Root,
            Items =
            [
                new DownloadItem
                {
                    RelativePath = "patch.zip",
                    Url = new Uri("https://cdn.example/patch.zip"),
                    Size = 0,
                    IsSizeKnown = false,
                    Md5 = Convert.ToHexStringLower(MD5.HashData(payload)),
                },
            ],
        });

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Failures));
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(fixture.Root, "patch.zip")));
    }

    [Fact]
    public async Task FileDownloaderPassesUnknownLengthThroughToSharedEngine()
    {
        using var fixture = new TempFixture();
        var payload = "regular patch archive through adapter"u8.ToArray();
        using var http = new HttpClient(new StaticHandler(payload));
        using var downloader = new EngineFileDownloader(
            http,
            Path.Combine(fixture.Root, "state"),
            new DownloadEngineOptions { FreeSpaceMarginBytes = 0 },
            concurrency: 1);
        var destination = Path.Combine(fixture.Root, "patch.zip");
        var source = new Uri("https://cdn.example/patch.zip");

        Assert.Equal(payload.Length, await downloader.TryGetSizeAsync(source, CancellationToken.None));

        var result = await downloader.DownloadAsync(new FileDownloadRequest
        {
            Source = source,
            DestinationPath = destination,
            ExpectedSize = -1,
            ExpectedMd5 = Convert.ToHexStringLower(MD5.HashData(payload)),
            RelativePath = "patch.zip",
        }, null, CancellationToken.None);

        Assert.Equal(payload.Length, result.Size);
        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
    }

    private sealed class StaticHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
                RequestMessage = request,
            });
    }

    private sealed class TempFixture : IDisposable
    {
        public TempFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "HyperLauncher-DownloadTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
