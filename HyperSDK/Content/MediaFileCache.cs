using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HyperSDK.Abstractions;

namespace HyperSDK.Content;

public enum MediaCacheKind
{
    Image,
    Video,
}

public sealed record MediaFileCacheOptions
{
    public long ImageBudgetBytes { get; init; } = 256L * 1024 * 1024;

    public long VideoBudgetBytes { get; init; } = 512L * 1024 * 1024;

    public long MaxImageFileBytes { get; init; } = 16L * 1024 * 1024;

    public long MaxVideoFileBytes { get; init; } = 512L * 1024 * 1024;

    public TimeSpan Freshness { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan EvictionGracePeriod { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 实际渲染媒体的磁盘缓存。以 URL 哈希作为身份，分图片/视频预算淘汰，并用代次取消防止清理后的旧请求重新提交。
/// </summary>
public sealed class MediaFileCache : IDisposable
{
    public const string DefaultSubdirectory = "Media";

    private const string ImagesDirectoryName = "Images";
    private const string VideosDirectoryName = "Videos";
    private const int CopyBufferSize = 81_920;

    private static readonly HashSet<string> ImageExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".avif", ".bmp", ".gif", ".jpeg", ".jpg", ".png", ".webp",
    ];

    private static readonly HashSet<string> VideoExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".avi", ".m4v", ".mkv", ".mov", ".mp4", ".ts", ".webm",
    ];

    private readonly HttpClient _http;
    private readonly bool _disposeHttpClient;
    private readonly string _rootDirectory;
    private readonly MediaFileCacheOptions _options;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private readonly ConcurrentDictionary<CacheKey, Lazy<Task<string?>>> _downloads = new();
    private readonly SemaphoreSlim _imageEviction = new(1, 1);
    private readonly SemaphoreSlim _videoEviction = new(1, 1);
    private readonly SemaphoreSlim _commitGate = new(1, 1);
    private readonly Lock _stateGate = new();
    private readonly Task _initialization;
    private long _imageBytes;
    private long _videoBytes;
    private CancellationTokenSource _generationCancellation = new();
    private int _generation;
    private int _disposed;

    public MediaFileCache(
        HttpClient httpClient,
        BootstrapContext context,
        MediaFileCacheOptions? options = null,
        TimeProvider? timeProvider = null,
        bool disposeHttpClient = false)
        : this(httpClient, ResolveDirectory(context), options, timeProvider, disposeHttpClient)
    {
    }

    public MediaFileCache(
        HttpClient httpClient,
        string rootDirectory,
        MediaFileCacheOptions? options = null,
        TimeProvider? timeProvider = null,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        _http = httpClient;
        _disposeHttpClient = disposeHttpClient;
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _options = options ?? new MediaFileCacheOptions();
        _time = timeProvider ?? TimeProvider.System;
        ValidateOptions(_options);

        _initialization = Task.Run(InitializeCache);
    }

    public string RootDirectory => _rootDirectory;

    public event EventHandler? Clearing;

    public string? TryGetFresh(string url, MediaCacheKind kind)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateKind(kind);
        if (BudgetBytes(kind) == 0) return null;

        var canonicalUrl = ValidateAndCanonicalizeUrl(url);
        var path = PathFor(new CacheKey(kind, canonicalUrl));
        if (!IsFresh(path)) return null;

        Touch(path);
        return path;
    }

    public async Task<string?> GetAsync(
        string url,
        MediaCacheKind kind,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        ValidateKind(kind);
        if (BudgetBytes(kind) == 0) return null;

        var canonicalUrl = ValidateAndCanonicalizeUrl(url);
        var key = new CacheKey(kind, canonicalUrl);
        var path = PathFor(key);

        if (IsFresh(path))
        {
            Touch(path);
            return path;
        }

        var shared = StartDownload(key, path);

        if (File.Exists(path))
        {
            Touch(path);
            return path;
        }

        return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 下载媒体到内存字节，不落盘。用于清除缓存后本次会话内继续循环播放，
    /// 避免重新写回磁盘缓存，同时避免远程 HTTP seek 卡顿。
    /// </summary>
    public async Task<byte[]?> GetBytesAsync(
        string url,
        MediaCacheKind kind,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateKind(kind);

        var canonicalUrl = ValidateAndCanonicalizeUrl(url);
        var maxBytes = MaxFileBytes(kind);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _disposeCancellation.Token);
        var downloadToken = lifetime.Token;

        using var request = new HttpRequestMessage(HttpMethod.Get, canonicalUrl);
        using var response = await SendAsync(request, downloadToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        ValidateResponse(response, kind, maxBytes);

        await using var source = await response.Content
            .ReadAsStreamAsync(downloadToken)
            .ConfigureAwait(false);

        if (response.Content.Headers.ContentLength is > 0 and var length && length <= Array.MaxLength)
        {
            var bytes = GC.AllocateUninitializedArray<byte>((int)length);
            for (var offset = 0; offset < bytes.Length;)
            {
                var read = await ReadAsync(source, bytes.AsMemory(offset), downloadToken).ConfigureAwait(false);
                if (read == 0) throw new HttpRequestException("媒体响应在完整下载前已中断。");
                offset += read;
            }
            return bytes;
        }

        using var memory = new MemoryStream();
        var total = await CopyBodyAsync(source, memory, maxBytes, downloadToken).ConfigureAwait(false);
        return total == 0 ? null : memory.ToArray();
    }

    public Task<long> MeasureAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Measure(cancellationToken), cancellationToken);

    public bool Discard(string url, MediaCacheKind kind)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateKind(kind);

        var canonicalUrl = ValidateAndCanonicalizeUrl(url);
        var path = PathFor(new CacheKey(kind, canonicalUrl));

        _commitGate.Wait();
        try
        {
            var length = EntryLength(path);
            if (length == 0 && !File.Exists(path)) return true;
            if (!TryDelete(path)) return false;
            ref var total = ref BytesFor(kind);
            total = Math.Max(0, total - length);
            return true;
        }
        finally
        {
            _commitGate.Release();
        }
    }

    public Task<long> ClearAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        NotifyClearing();
        return Task.Run(async () =>
        {
            await _initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
            return Clear(cancellationToken);
        }, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _disposeCancellation.Cancel();
        if (_disposeHttpClient) _http.Dispose();
    }

    private Task<string?> StartDownload(CacheKey key, string path)
    {
        lock (_stateGate)
        {
            Lazy<Task<string?>>? candidate = null;
            var generation = _generation;
            var generationToken = _generationCancellation.Token;
            candidate = new Lazy<Task<string?>>(
                () => DownloadAndRemoveAsync(
                    key,
                    path,
                    generation,
                    candidate!,
                    generationToken),
                LazyThreadSafetyMode.ExecutionAndPublication);
            // 在同一锁内开始下载并链接代次令牌，清理随后才可释放旧代次。
            return _downloads.GetOrAdd(key, candidate).Value;
        }
    }

    private async Task<string?> DownloadAndRemoveAsync(
        CacheKey key,
        string path,
        int generation,
        Lazy<Task<string?>> owner,
        CancellationToken generationToken)
    {
        try
        {
            return await DownloadAsync(key, path, generation, generationToken).ConfigureAwait(false);
        }
        finally
        {
            _downloads.TryRemove(KeyValuePair.Create(key, owner));
        }
    }

    private async Task<string?> DownloadAsync(
        CacheKey key,
        string path,
        int generation,
        CancellationToken generationToken)
    {
        var stalePath = File.Exists(path) ? path : null;
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        var maxBytes = MaxFileBytes(key.Kind);

        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                generationToken,
                _disposeCancellation.Token);
            var downloadToken = lifetime.Token;

            await _initialization.WaitAsync(downloadToken).ConfigureAwait(false);
            Directory.CreateDirectory(directory);

            using var request = new HttpRequestMessage(HttpMethod.Get, key.Url);
            using var response = await SendAsync(request, downloadToken).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();
            ValidateResponse(response, key.Kind, maxBytes);
            var expectedLength = response.Content.Headers.ContentLength;

            await using var source = await response.Content
                .ReadAsStreamAsync(downloadToken)
                .ConfigureAwait(false);
            long total;
            await using (var destination = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                total = await CopyBodyAsync(source, destination, maxBytes, downloadToken).ConfigureAwait(false);
                await destination.FlushAsync(downloadToken).ConfigureAwait(false);
            }

            if (total == 0) throw new HttpRequestException("媒体响应不包含有效数据。");
            if (expectedLength is { } length && total != length)
                throw new HttpRequestException("媒体响应在完整下载前已中断。");

            // 发布前设置时间戳，避免读者与设置时间戳的文件句柄争用。
            SetTimes(temporary, _time.GetUtcNow());
            bool overBudget;
            await _commitGate.WaitAsync(downloadToken).ConfigureAwait(false);
            try
            {
                if (generation != _generation) return null;
                var previousLength = EntryLength(path);
                File.Move(temporary, path, overwrite: true);
                overBudget = (BytesFor(key.Kind) += total - previousLength) > BudgetBytes(key.Kind);
            }
            finally
            {
                _commitGate.Release();
            }

            if (overBudget)
                await EvictOverBudgetAsync(key.Kind, path, generation, downloadToken).ConfigureAwait(false);

            if (generation != Volatile.Read(ref _generation)) return null;
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is not StackOverflowException and not OutOfMemoryException)
        {
            TryDelete(temporary);

            if (generation == Volatile.Read(ref _generation) &&
                stalePath is not null &&
                File.Exists(stalePath))
            {
                Touch(stalePath);
                return stalePath;
            }

            if (ex is OperationCanceledException &&
                (_disposeCancellation.IsCancellationRequested || generationToken.IsCancellationRequested))
            {
                return null;
            }

            Trace.WriteLine($"[media-cache] download failed ({ex.GetType().Name}).");
            return null;
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.RequestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token,
            cancellationToken);
        return await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            linked.Token).ConfigureAwait(false);
    }

    private async ValueTask<int> ReadAsync(
        Stream source,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.RequestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token,
            cancellationToken);
        return await source.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
    }

    private async Task<long> CopyBodyAsync(Stream source, Stream destination, long maxBytes, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await ReadAsync(source, buffer.AsMemory(0, CopyBufferSize), ct).ConfigureAwait(false);
                if (read == 0) return total;
                if (read > maxBytes - total)
                    throw new HttpRequestException("媒体文件超过缓存允许的单文件大小。",
                        inner: null, HttpStatusCode.RequestEntityTooLarge);

                total += read;
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task EvictOverBudgetAsync(MediaCacheKind kind, string protectedPath, int generation, CancellationToken ct)
    {
        var gate = kind == MediaCacheKind.Image ? _imageEviction : _videoEviction;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _commitGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (generation != _generation || BytesFor(kind) <= BudgetBytes(kind)) return;
            }
            finally
            {
                _commitGate.Release();
            }

            var cutoff = _time.GetUtcNow().UtcDateTime - _options.EvictionGracePeriod;
            var files = EnumerateMediaFiles(DirectoryFor(kind))
                .Where(file => !string.Equals(file.FullName, protectedPath, StringComparison.OrdinalIgnoreCase) &&
                               file.LastAccessTimeUtc <= cutoff)
                .OrderBy(static file => file.LastAccessTimeUtc)
                .ToArray();
            await _commitGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (generation == _generation) DeleteOverBudget(kind, files, cutoff, ct);
            }
            finally
            {
                _commitGate.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void DeleteOverBudget(MediaCacheKind kind, FileInfo[] files, DateTime cutoff, CancellationToken ct)
    {
        ref var total = ref BytesFor(kind);
        var budget = BudgetBytes(kind);
        foreach (var file in files)
        {
            if (total <= budget) break;
            ct.ThrowIfCancellationRequested();
            file.Refresh();
            if (!file.Exists || file.LastAccessTimeUtc > cutoff) continue;
            var length = file.Length;
            if (TryDelete(file.FullName)) total = Math.Max(0, total - length);
        }
    }

    private long Measure(CancellationToken cancellationToken)
    {
        long total = 0;
        foreach (var directory in CacheDirectories())
        {
            if (!Directory.Exists(directory)) continue;

            try
            {
                foreach (var file in EnumerateMediaFiles(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    total = checked(total + file.Length);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[media-cache] measure skipped a directory ({ex.GetType().Name}).");
            }
        }

        return total;
    }

    private long Clear(CancellationToken cancellationToken)
    {
        _commitGate.Wait(cancellationToken);
        long released = 0;
        try
        {
            CancellationTokenSource previousGeneration;
            lock (_stateGate)
            {
                _generation++;
                previousGeneration = _generationCancellation;
                _generationCancellation = new CancellationTokenSource();
                _downloads.Clear();
            }
            using (previousGeneration) previousGeneration.Cancel();

            foreach (var kind in new[] { MediaCacheKind.Image, MediaCacheKind.Video })
            {
                var directory = DirectoryFor(kind);
                if (!Directory.Exists(directory))
                {
                    BytesFor(kind) = 0;
                    continue;
                }

                FileInfo[] files;
                try
                {
                    files = new DirectoryInfo(directory).GetFiles();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[media-cache] clear skipped a directory ({ex.GetType().Name}).");
                    continue;
                }

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var length = file.Length;
                        File.Delete(file.FullName);
                        if (!file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                            BytesFor(kind) = Math.Max(0, BytesFor(kind) - length);
                        released = checked(released + length);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[media-cache] could not delete an entry ({ex.GetType().Name}).");
                    }
                }
            }
        }
        finally
        {
            _commitGate.Release();
        }

        return released;
    }

    private bool IsFresh(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var writtenAt = File.GetLastWriteTimeUtc(path);
            return _time.GetUtcNow().UtcDateTime - writtenAt <= _options.Freshness;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[media-cache] entry metadata unreadable ({ex.GetType().Name}).");
            return false;
        }
    }

    private void Touch(string path)
    {
        try
        {
            var now = _time.GetUtcNow().UtcDateTime;
            if (now - File.GetLastAccessTimeUtc(path) >= _options.EvictionGracePeriod)
                File.SetLastAccessTimeUtc(path, now);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[media-cache] entry access time was not updated ({ex.GetType().Name}).");
        }
    }

    private static void SetTimes(string path, DateTimeOffset time)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, time.UtcDateTime);
            File.SetLastAccessTimeUtc(path, time.UtcDateTime);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[media-cache] entry timestamps were not updated ({ex.GetType().Name}).");
        }
    }

    private string PathFor(CacheKey key)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(key.Url));
        var extension = SafeExtension(key.Url, key.Kind);
        return Path.Combine(DirectoryFor(key.Kind), Convert.ToHexStringLower(digest) + extension);
    }

    private string DirectoryFor(MediaCacheKind kind) =>
        Path.Combine(_rootDirectory, kind == MediaCacheKind.Image ? ImagesDirectoryName : VideosDirectoryName);

    private IEnumerable<string> CacheDirectories()
    {
        yield return DirectoryFor(MediaCacheKind.Image);
        yield return DirectoryFor(MediaCacheKind.Video);
    }

    private static IEnumerable<FileInfo> EnumerateMediaFiles(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles()
            .Where(static file => !file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    private void CleanupTemporaryFiles()
    {
        foreach (var directory in CacheDirectories())
        {
            try
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var path in Directory.EnumerateFiles(directory, "*.tmp")) TryDelete(path);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[media-cache] temporary cleanup did not complete ({ex.GetType().Name}).");
            }
        }
    }

    private void InitializeCache()
    {
        _commitGate.Wait();
        try
        {
            CleanupTemporaryFiles();
            foreach (var kind in new[] { MediaCacheKind.Image, MediaCacheKind.Video })
            {
                try
                {
                    var directory = DirectoryFor(kind);
                    if (!Directory.Exists(directory)) continue;

                    var files = EnumerateMediaFiles(directory).ToArray();
                    var length = files.Sum(static file => file.Length);
                    BytesFor(kind) = length;
                    if (length > BudgetBytes(kind))
                        DeleteOverBudget(kind, [.. files.OrderBy(static file => file.LastAccessTimeUtc)], DateTime.MaxValue, CancellationToken.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine($"[media-cache] startup eviction did not complete ({ex.GetType().Name}).");
                }
            }
        }
        finally
        {
            _commitGate.Release();
        }
    }

    private ref long BytesFor(MediaCacheKind kind) =>
        ref (kind == MediaCacheKind.Image ? ref _imageBytes : ref _videoBytes);

    private static long EntryLength(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    private long BudgetBytes(MediaCacheKind kind) =>
        kind == MediaCacheKind.Image ? _options.ImageBudgetBytes : _options.VideoBudgetBytes;

    private long MaxFileBytes(MediaCacheKind kind) =>
        kind == MediaCacheKind.Image ? _options.MaxImageFileBytes : _options.MaxVideoFileBytes;

    private static string ValidateAndCanonicalizeUrl(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("媒体缓存仅接受绝对 HTTP 或 HTTPS URL。", nameof(url));
        }

        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri.AbsoluteUri;
    }

    private static void ValidateKind(MediaCacheKind kind)
    {
        if (kind is not MediaCacheKind.Image and not MediaCacheKind.Video)
            throw new ArgumentOutOfRangeException(nameof(kind));
    }

    private static void ValidateResponse(
        HttpResponseMessage response,
        MediaCacheKind kind,
        long maxBytes)
    {
        if (response.Content.Headers.ContentLength is long contentLength)
        {
            if (contentLength == 0) throw new HttpRequestException("媒体响应不包含有效数据。");
            if (contentLength > maxBytes)
            {
                throw new HttpRequestException(
                    "媒体文件超过缓存允许的单文件大小。",
                    inner: null,
                    HttpStatusCode.RequestEntityTooLarge);
            }
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(mediaType)) return;

        var matchesKind = kind == MediaCacheKind.Image
            ? mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            : mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(mediaType, "application/mp4", StringComparison.OrdinalIgnoreCase);
        var genericBinary =
            string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "binary/octet-stream", StringComparison.OrdinalIgnoreCase);

        if (!matchesKind && !genericBinary)
            throw new HttpRequestException("响应的内容类型与媒体类型不匹配。");
    }

    private static string SafeExtension(string url, MediaCacheKind kind)
    {
        var extension = Path.GetExtension(new Uri(url).AbsolutePath.AsSpan());
        var allowList = kind == MediaCacheKind.Image ? ImageExtensions : VideoExtensions;
        return allowList.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(extension, out var canonical)
            ? canonical
            : string.Empty;
    }

    private static void ValidateOptions(MediaFileCacheOptions options)
    {
        if (options.ImageBudgetBytes < 0 || options.VideoBudgetBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "缓存总预算不能为负数。");
        if (options.MaxImageFileBytes <= 0 || options.MaxVideoFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "单文件上限必须大于零。");
        if ((options.ImageBudgetBytes > 0 && options.MaxImageFileBytes > options.ImageBudgetBytes) ||
            (options.VideoBudgetBytes > 0 && options.MaxVideoFileBytes > options.VideoBudgetBytes))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "单文件上限不能超过对应分区预算。");
        }
        if (options.Freshness <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "新鲜期必须大于零。");
        if (options.RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "请求超时必须大于零。");
        if (options.EvictionGracePeriod < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "淘汰保护期不能为负数。");
    }

    private void NotifyClearing()
    {
        var handlers = Clearing;
        if (handlers is null) return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[media-cache] clearing observer failed ({ex.GetType().Name}).");
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[media-cache] could not delete an entry ({ex.GetType().Name}).");
            return false;
        }
    }

    private static string ResolveDirectory(BootstrapContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrWhiteSpace(context.CacheDirectory))
            return Path.Combine(context.CacheDirectory, DefaultSubdirectory);

        var dataDirectory = string.IsNullOrWhiteSpace(context.DataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperLauncher")
            : context.DataDirectory;
        return Path.Combine(dataDirectory, "Cache", DefaultSubdirectory);
    }

    private readonly record struct CacheKey(MediaCacheKind Kind, string Url);
}
