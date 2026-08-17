using System.Net;
using HyperSDK.Content;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class MediaFileCacheTests
{
    [Fact]
    public async Task FirstRequestDownloadsAndSecondRequestUsesDisk()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [1, 2, 3, 4])));
        using var cache = fixture.CreateCache();

        var first = await cache.GetAsync("https://example.test/banner.png", MediaCacheKind.Image);
        var second = await cache.GetAsync("https://example.test/banner.png", MediaCacheKind.Image);

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.Equal(first, cache.TryGetFresh("https://example.test/banner.png", MediaCacheKind.Image));
        Assert.True(Path.IsPathFullyQualified(first));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(first));
        Assert.Equal(1, fixture.RequestCount);
    }

    [Fact]
    public async Task FreshLookupNeverStartsNetworkRequest()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [1, 2, 3])));
        using var cache = fixture.CreateCache();
        const string url = "https://example.test/background.mp4";

        Assert.Null(cache.TryGetFresh(url, MediaCacheKind.Video));
        Assert.Equal(0, fixture.RequestCount);

        var downloaded = await cache.GetAsync(url, MediaCacheKind.Video);
        Assert.Equal(downloaded, cache.TryGetFresh(url, MediaCacheKind.Video));
        Assert.Equal(1, fixture.RequestCount);
    }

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
    public async Task ConcurrentRequestsShareOneDownload()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new CacheFixture(async (_, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            return Response(HttpStatusCode.OK, [4, 3, 2, 1]);
        });
        using var cache = fixture.CreateCache();
        const string url = "https://example.test/movie.mp4";

        var requests = Enumerable.Range(0, 8)
            .Select(_ => cache.GetAsync(url, MediaCacheKind.Video))
            .ToArray();
        await WaitUntilAsync(() => fixture.RequestCount == 1);
        release.SetResult();

        var paths = await Task.WhenAll(requests);
        Assert.All(paths, path => Assert.Equal(paths[0], path));
        Assert.Equal(1, fixture.RequestCount);
    }

    [Fact]
    public async Task ConcurrentDistinctDownloadsKeepReturnedPathsAlive()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new CacheFixture(async (request, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            return Response(HttpStatusCode.OK, request == 1 ? [1, 1, 1, 1] : [2, 2, 2, 2]);
        });
        using var cache = fixture.CreateCache(new MediaFileCacheOptions
        {
            ImageBudgetBytes = 4,
            MaxImageFileBytes = 4,
        });

        var first = cache.GetAsync("https://example.test/concurrent-a.png", MediaCacheKind.Image);
        var second = cache.GetAsync("https://example.test/concurrent-b.png", MediaCacheKind.Image);
        await WaitUntilAsync(() => fixture.RequestCount == 2);
        release.SetResult();

        var paths = await Task.WhenAll(first, second);

        Assert.All(paths, path => Assert.True(path is not null && File.Exists(path)));
        Assert.Equal(8, await cache.MeasureAsync());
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
    public async Task FileOverLimitIsNotPersisted()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [1, 2, 3, 4, 5])));
        using var cache = fixture.CreateCache(new MediaFileCacheOptions
        {
            MaxImageFileBytes = 4,
        });

        var path = await cache.GetAsync("https://example.test/too-large.png", MediaCacheKind.Image);

        Assert.Null(path);
        Assert.Equal(0, await cache.MeasureAsync());
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EmptyOrWrongTypeResponseIsNotPersisted()
    {
        using var fixture = new CacheFixture((request, _) =>
        {
            var response = Response(
                HttpStatusCode.OK,
                request == 1 ? [] : "<html>error</html>"u8.ToArray());
            if (request == 2)
            {
                response.Content.Headers.ContentType =
                    new System.Net.Http.Headers.MediaTypeHeaderValue("text/html");
            }

            return Task.FromResult(response);
        });
        using var cache = fixture.CreateCache();

        Assert.Null(await cache.GetAsync("https://example.test/empty.png", MediaCacheKind.Image));
        Assert.Null(await cache.GetAsync("https://example.test/error.mp4", MediaCacheKind.Video));
        Assert.Equal(0, await cache.MeasureAsync());
    }

    [Fact]
    public async Task TruncatedResponseIsNotPersisted()
    {
        using var fixture = new CacheFixture((_, _) =>
        {
            var response = Response(HttpStatusCode.OK, [1, 2, 3]);
            response.Content.Headers.ContentLength = 4;
            return Task.FromResult(response);
        });
        using var cache = fixture.CreateCache();

        var path = await cache.GetAsync("https://example.test/truncated.mp4", MediaCacheKind.Video);

        Assert.Null(path);
        Assert.Equal(0, await cache.MeasureAsync());
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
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
    public async Task ClearNotifiesBeforeDeletingEntries()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [1, 2, 3])));
        using var cache = fixture.CreateCache();
        var path = Assert.IsType<string>(await cache.GetAsync(
            "https://example.test/notify.png",
            MediaCacheKind.Image));
        var existedWhenNotified = false;
        cache.Clearing += (_, _) => existedWhenNotified = File.Exists(path);

        await cache.ClearAsync();

        Assert.True(existedWhenNotified);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task NewInstanceReusesDiskEntryWithoutNetwork()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [3, 1, 4])));
        const string url = "https://example.test/persisted.webp";

        using (var first = fixture.CreateCache())
        {
            Assert.NotNull(await first.GetAsync(url, MediaCacheKind.Image));
        }

        using (var second = fixture.CreateCache())
        {
            Assert.NotNull(await second.GetAsync(url, MediaCacheKind.Image));
        }

        Assert.Equal(1, fixture.RequestCount);
    }

    [Fact]
    public async Task DiscardRemovesPersistedEntry()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [3, 1, 4])));
        using var cache = fixture.CreateCache();
        const string url = "https://example.test/invalid.mp4";
        var path = Assert.IsType<string>(await cache.GetAsync(url, MediaCacheKind.Video));

        var discarded = cache.Discard(url, MediaCacheKind.Video);

        Assert.True(discarded);
        Assert.False(File.Exists(path));
        Assert.Null(cache.TryGetFresh(url, MediaCacheKind.Video));
        Assert.Equal(0, await cache.MeasureAsync());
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

    [Fact]
    public async Task ConstructionEvictsEntriesAboveBudget()
    {
        using var fixture = new CacheFixture((request, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, request == 1 ? [1, 1, 1, 1] : [2, 2, 2, 2])));
        string oldPath;
        string recentPath;

        using (var initial = fixture.CreateCache())
        {
            oldPath = Assert.IsType<string>(await initial.GetAsync(
                "https://example.test/startup-old.png",
                MediaCacheKind.Image));
            recentPath = Assert.IsType<string>(await initial.GetAsync(
                "https://example.test/startup-recent.png",
                MediaCacheKind.Image));
            File.SetLastAccessTimeUtc(oldPath, DateTime.UtcNow.AddDays(-10));
        }

        using var limited = fixture.CreateCache(new MediaFileCacheOptions
        {
            ImageBudgetBytes = 4,
            MaxImageFileBytes = 4,
        });

        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(recentPath));
        Assert.Equal(4, await limited.MeasureAsync());
    }

    [Fact]
    public async Task ZeroBudgetDisablesPartitionWithoutNetwork()
    {
        using var fixture = new CacheFixture((_, _) =>
            Task.FromResult(Response(HttpStatusCode.OK, [1, 2, 3])));
        using var cache = fixture.CreateCache(new MediaFileCacheOptions
        {
            ImageBudgetBytes = 0,
        });

        Assert.Null(await cache.GetAsync("https://example.test/disabled.png", MediaCacheKind.Image));
        Assert.Null(cache.TryGetFresh("https://example.test/disabled.png", MediaCacheKind.Image));
        Assert.Equal(0, fixture.RequestCount);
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
