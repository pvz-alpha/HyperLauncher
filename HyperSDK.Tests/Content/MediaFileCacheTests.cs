using System.Net;
using HyperSDK.Content;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class MediaFileCacheTests
{
    [Fact]
    public async Task ExpiredEntryFallsBackWhenRefreshFails()
    {
        using var fixture = new CacheFixture((request, _) => Task.FromResult(
            request == 1
                ? Response(HttpStatusCode.OK, [7, 8, 9])
                : Response(HttpStatusCode.ServiceUnavailable, [])));
        using var cache = fixture.CreateCache();
        var url = "https://example.test/background.jpg";
        var cached = Assert.IsType<string>(await cache.GetAsync(url, MediaCacheKind.Image));
        File.SetLastWriteTimeUtc(cached, DateTime.UtcNow.AddDays(-31));

        var fallback = await cache.GetAsync(url, MediaCacheKind.Image);

        Assert.Equal(cached, fallback);
        Assert.Equal(new byte[] { 7, 8, 9 }, await File.ReadAllBytesAsync(cached));
        Assert.Equal(2, fixture.RequestCount);
    }

    [Fact]
    public async Task ExpiredEntryReturnsImmediatelyAndRefreshesInBackground()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new CacheFixture(async (request, cancellationToken) =>
        {
            if (request == 2) await release.Task.WaitAsync(cancellationToken);
            return Response(
                HttpStatusCode.OK,
                request == 1 ? [1, 2, 3] : [4, 5, 6]);
        });
        using var cache = fixture.CreateCache();
        const string url = "https://example.test/stale.jpg";
        var cached = Assert.IsType<string>(await cache.GetAsync(url, MediaCacheKind.Image));
        File.SetLastWriteTimeUtc(cached, DateTime.UtcNow.AddDays(-31));

        var fallback = await cache.GetAsync(url, MediaCacheKind.Image);

        Assert.Equal(cached, fallback);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(cached));
        await WaitUntilAsync(() => fixture.RequestCount == 2);
        release.SetResult();
        await WaitUntilAsync(() => File.ReadAllBytes(cached).SequenceEqual(new byte[] { 4, 5, 6 }));
    }

    [Fact]
    public async Task CancellingOneWaiterDoesNotCancelSharedDownload()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new CacheFixture(async (_, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            return Response(HttpStatusCode.OK, [5, 6, 7]);
        });
        using var cache = fixture.CreateCache();
        using var cancellation = new CancellationTokenSource();
        const string url = "https://example.test/shared.mp4";

        var cancelledWaiter = cache.GetAsync(url, MediaCacheKind.Video, cancellation.Token);
        var remainingWaiter = cache.GetAsync(url, MediaCacheKind.Video);
        await WaitUntilAsync(() => fixture.RequestCount == 1);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
        release.SetResult();
        Assert.NotNull(await remainingWaiter);
        Assert.Equal(1, fixture.RequestCount);
    }

    [Fact]
    public async Task ClearPreventsEarlierDownloadFromCommitting()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new CacheFixture(async (_, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            return Response(HttpStatusCode.OK, [9, 8, 7, 6]);
        });
        using var cache = fixture.CreateCache();

        var download = cache.GetAsync("https://example.test/slow.mp4", MediaCacheKind.Video);
        await WaitUntilAsync(() => fixture.RequestCount == 1);
        await cache.ClearAsync();
        release.SetResult();

        Assert.Null(await download);
        Assert.Equal(0, await cache.MeasureAsync());
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CapacityEvictionRemovesLeastRecentlyUsedFile()
    {
        using var fixture = new CacheFixture((request, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, request == 1 ? [1, 1, 1, 1] : [2, 2, 2, 2])));
        using var cache = fixture.CreateCache(new MediaFileCacheOptions
        {
            ImageBudgetBytes = 4,
            MaxImageFileBytes = 4,
        });
        var oldPath = Assert.IsType<string>(await cache.GetAsync(
            "https://example.test/old.png",
            MediaCacheKind.Image));
        File.SetLastAccessTimeUtc(oldPath, DateTime.UtcNow.AddDays(-10));

        var currentPath = Assert.IsType<string>(await cache.GetAsync(
            "https://example.test/current.png",
            MediaCacheKind.Image));

        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(currentPath));
        Assert.Equal(4, await cache.MeasureAsync());
    }

    private static HttpResponseMessage Response(HttpStatusCode statusCode, byte[] payload) => new(statusCode)
    {
        Content = new ByteArrayContent(payload),
    };

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private sealed class CacheFixture : IDisposable
    {
        private readonly HttpClient _http;
        private int _requestCount;

        public CacheFixture(Func<int, CancellationToken, Task<HttpResponseMessage>> responseFactory)
        {
            Root = Path.Combine(Path.GetTempPath(), "HyperLauncher.Tests", Guid.NewGuid().ToString("N"));
            _http = new HttpClient(new StubHandler(async (_, cancellationToken) =>
            {
                var request = Interlocked.Increment(ref _requestCount);
                return await responseFactory(request, cancellationToken);
            }));
        }

        public string Root { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public MediaFileCache CreateCache(MediaFileCacheOptions? options = null) =>
            new(_http, Root, options);

        public void Dispose()
        {
            _http.Dispose();
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
