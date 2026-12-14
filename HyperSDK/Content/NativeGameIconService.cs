using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;

namespace HyperSDK.Content;

/// <summary>
/// 校验 Windows ICO 文件头、目录项边界和内嵌图像负载，拒绝截断或伪装的非 ICO 响应。
/// 对应官方 CGameIconMgr 的 ICO 检查（0x1401B8FA0）。
/// </summary>
public static class IcoValidator
{
    public const int MaxIcoBytes = 64 * 1024 * 1024;
    private const int IconDirSize = 6;
    private const int IconDirEntrySize = 16;
    private const int MaxEntries = 256;
    private const int BitmapInfoHeaderMinSize = 40;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsValidIco(ReadOnlySpan<byte> data)
    {
        if (data.Length < IconDirSize + IconDirEntrySize || data.Length > MaxIcoBytes)
            return false;

        // ICO 头固定为 00 00 01 00（idReserved=0, idType=1）。
        if (data[0] != 0 || data[1] != 0 || data[2] != 1 || data[3] != 0)
            return false;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (count is 0 or > MaxEntries)
            return false;

        var headerEnd = IconDirSize + count * IconDirEntrySize;
        if (headerEnd > data.Length)
            return false;

        for (var i = 0; i < count; i++)
        {
            var entry = data.Slice(IconDirSize + i * IconDirEntrySize, IconDirEntrySize);
            var bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4));
            var imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(12, 4));

            if (bytesInRes == 0 || imageOffset < (uint)headerEnd)
                return false;

            var end = (long)imageOffset + bytesInRes;
            if (end > data.Length)
                return false;

            var payload = data.Slice((int)imageOffset, (int)bytesInRes);
            if (!IsValidImagePayload(payload))
                return false;
        }

        return true;
    }

    public static bool IsValidIcoFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            var full = LongPath.Full(path);
            if (!OfficialStaging.IsPlain(full, 0)) return false;

            var length = DurableFile.LengthOf(full);
            if (length < IconDirSize + IconDirEntrySize || length > MaxIcoBytes) return false;

            var bytes = File.ReadAllBytes(LongPath.Io(full));
            return IsValidIco(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsValidImagePayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= 24 && payload[..8].SequenceEqual(PngSignature))
            return true;

        if (payload.Length < BitmapInfoHeaderMinSize)
            return false;

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        if (headerSize < BitmapInfoHeaderMinSize || headerSize > (uint)payload.Length)
            return false;

        var width = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(12, 2));
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(14, 2));

        return width > 0 && height > 0 && planes <= 1 &&
               bitCount is 1 or 4 or 8 or 16 or 24 or 32;
    }
}

/// <summary>
/// 对应官方 1.7.3 CGameIconMgr（0x1401BA250 / 0x1401B9D40 / 0x1401BAAA0 / 0x1401B9120 / 0x1403E7080 / 0x1403D6FA0）：
/// 通过原生 /api/proxy/batch_proxy 查询 get_game_icon 的 icon 字段，以 .part + 重试下载并校验 ICO 后发布本地缓存，
/// 先通知订阅方再清理旧缓存，并按渠道规则限定应用窗口与托盘图标的作用范围。
/// 保留 HyperLauncher 自身的缓存目录命名（&lt;DataDirectory&gt;/Icons/Remote）。
/// </summary>
public sealed class NativeGameIconService : INativeGameIconService, IDisposable
{
    public const string GetGameIconKind = "get_game_icon";
    private const int MaxDownloadAttempts = 3;
    private const int CompareChunkBytes = 64 * 1024;

    private static readonly MediaTypeHeaderValue JsonContentType = new("application/json");

    private readonly HttpClient _http;
    private readonly BootstrapContext _bootstrap;
    private readonly ISettingsService? _settings;
    private readonly ITelemetry? _telemetry;
    private readonly string _cacheDirectory;
    private readonly string _tempDirectory;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, CachedIconEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _appliedUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Signal<bool> _iconsUpdated = new();
    private readonly Signal<string?> _appIconUpdated = new();

    private bool _disposed;

    private sealed record CachedIconEntry(string FilePath, string TimestampDigits);
    private readonly record struct PendingCleanup(string Uuid, string? KeepPath);

    public NativeGameIconService(
        HttpClient httpClient,
        BootstrapContext bootstrap,
        ISettingsService? settings = null,
        ITelemetry? telemetry = null,
        string? cacheDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(bootstrap);

        _http = httpClient;
        _bootstrap = bootstrap;
        _settings = settings;
        _telemetry = telemetry;
        _cacheDirectory = LongPath.Full(cacheDirectory ?? Path.Combine(bootstrap.DataDirectory, "Icons", "Remote"));
        _tempDirectory = Path.Combine(_cacheDirectory, "tmp");

        LoadCache();
    }

    public IObservable<bool> IconsUpdated => _iconsUpdated.AsObservable();

    public IObservable<string?> AppIconUpdated => _appIconUpdated.AsObservable();

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    private LauncherRegion ActivePublisher => _settings?.Launcher.Publisher ?? _bootstrap.Region;

    /// <summary>
    /// 对应 0x1403AD690：仅合作单游戏分发渠道（如 bilibili）允许应用图标跟随首款游戏图标，
    /// 官服多游戏启动器始终保留自身默认应用图标。
    /// </summary>
    public static bool ShouldAppIconFollowGame(LauncherChannel channel) =>
        channel == LauncherChannel.Bilibili;

    public string? GetEffectiveAppIconPath(string? primaryGameFallbackPath = null)
    {
        if (!ShouldAppIconFollowGame(_bootstrap.Channel))
            return null;

        var primaryGame = KnownGames.All.Count > 0 ? KnownGames.All[0].AppCode : null;
        return primaryGame is null
            ? null
            : GetEffectiveGameIconPath(primaryGame, primaryGameFallbackPath, _bootstrap.Region);
    }

    public string? GetEffectiveGameIconPath(
        string appCode, string? fallbackPath = null, LauncherRegion? publisher = null)
    {
        if (string.IsNullOrWhiteSpace(appCode)) return fallbackPath;

        var targetPublisher = publisher ?? ActivePublisher;
        var uuid = ResolveGameUuid(appCode, targetPublisher);
        if (uuid is null) return fallbackPath;

        string? cachedPath;
        lock (_stateGate)
        {
            cachedPath = _cache.TryGetValue(uuid, out var entry) ? entry.FilePath : null;
        }

        if (cachedPath is not null)
        {
            // 对应 0x1401BC170：读取阶段仅确认文件存在，不在每次读取时重复解析整份 ICO。
            if (File.Exists(LongPath.Io(cachedPath)))
                return cachedPath;

            lock (_stateGate)
            {
                if (_cache.TryGetValue(uuid, out var current) &&
                    string.Equals(current.FilePath, cachedPath, StringComparison.OrdinalIgnoreCase))
                {
                    _cache.Remove(uuid);
                }
            }
        }

        return fallbackPath;
    }

    public async Task<bool> RefreshAsync(
        IReadOnlyDictionary<string, string>? fallbackIconPaths = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;
        if (!await _refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return false;

        try
        {
            var publisher = ActivePublisher;
            var channel = ResolveGameChannel(publisher);
            var options = LauncherApiOptions.ForRegion(publisher);
            var regionCode = publisher == LauncherRegion.Global ? "sg" : "cn";

            var targets = BuildQueryTargets(publisher, channel, regionCode);
            if (targets.Count == 0) return false;

            var results = await QueryRemoteIconsAsync(targets, channel, options, cancellationToken)
                .ConfigureAwait(false);
            if (results is null)
            {
                // 网络错误或协议解析失败时保留现有有效缓存，不清空既有图标（对应 0x1401B9D40）。
                return false;
            }

            string? primaryFallback = null;
            if (KnownGames.All.Count > 0 && fallbackIconPaths is not null)
                fallbackIconPaths.TryGetValue(KnownGames.All[0].AppCode, out primaryFallback);
            var appIconBefore = GetEffectiveAppIconPath(primaryFallback);

            var anyChanged = false;
            var pendingCleanups = new List<PendingCleanup>();

            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? fallbackPath = null;
                fallbackIconPaths?.TryGetValue(target.CanonicalAppCode, out fallbackPath);

                results.TryGetValue(target.WireAppCode, out var entry);
                var rawUrl = entry?.Icon?.Trim();

                if (string.IsNullOrEmpty(rawUrl))
                {
                    // 服务端明确返回空 icon 或省略该游戏项时撤回远程缓存并回退包内图标（对应 0x1401B9D40 / 0x1401BAAA0）。
                    if (WithdrawRemoteIcon(target.Uuid, out var cleanup))
                    {
                        anyChanged = true;
                        pendingCleanups.Add(cleanup);
                    }
                    continue;
                }

                if (!TryValidateRemoteIconUrl(rawUrl, out var uri))
                {
                    _telemetry?.Log(TelemetryLevel.Warning,
                        $"[native-icon] rejected invalid icon url for {target.CanonicalAppCode}.");
                    continue;
                }

                var (changed, cleanupAfterPublish) = await ApplyRemoteIconAsync(
                    target, uri, fallbackPath, cancellationToken).ConfigureAwait(false);
                if (changed)
                {
                    anyChanged = true;
                    if (cleanupAfterPublish is { } cleanup)
                        pendingCleanups.Add(cleanup);
                }
            }

            var appIconAfter = GetEffectiveAppIconPath(primaryFallback);
            var appIconChanged = !string.Equals(appIconBefore, appIconAfter, StringComparison.OrdinalIgnoreCase);

            // 对应 0x1401B9120：先发出变更通知让界面/快捷方式切到新图标，再清理同一 UUID 的旧缓存文件。
            if (!_disposed)
            {
                if (anyChanged) _iconsUpdated.OnNext(true);
                if (appIconChanged) _appIconUpdated.OnNext(appIconAfter);
            }

            foreach (var cleanup in pendingCleanups)
                DeleteCacheFilesForUuid(cleanup.Uuid, cleanup.KeepPath);

            return anyChanged;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning, "[native-icon] refresh failed; keeping cached icons.", ex);
            return false;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<IReadOnlyDictionary<string, NativeGameIconEntry>?> QueryRemoteIconsAsync(
        IReadOnlyList<GameIconTarget> targets,
        GameChannel channel,
        LauncherApiOptions options,
        CancellationToken cancellationToken)
    {
        var launcherAppCode = channel.LauncherAppCode;
        var launcherSubChannel = channel.LauncherSubChannel;
        var parameters = new Dictionary<string, NativeGameIconParams>(targets.Count, StringComparer.Ordinal);
        foreach (var target in targets)
        {
            parameters[target.WireAppCode] = new NativeGameIconParams
            {
                AppCode = target.WireAppCode,
                Channel = channel.Channel,
                Version = "",
                Platform = "Windows",
                SubChannel = channel.SubChannel,
                Source = "",
                LauncherAppCode = launcherAppCode,
                LauncherSubChannel = launcherSubChannel,
                PatchEncrypt = false,
            };
        }

        var envelope = new NativeProxyEnvelope
        {
            Seq = Clock().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ProxyRequests =
            [
                new NativeProxyRequest
                {
                    Kind = GetGameIconKind,
                    GameIcon = new NativeGameIconRequest(parameters),
                },
            ],
        };

        var body = JsonSerializer.Serialize(envelope, GameContentJsonContext.Default.NativeProxyEnvelope);
        var endpoint = new Uri(options.BaseAddress, LiveGameContentResolver.BatchProxyPath);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, JsonContentType),
        };
        if (!string.IsNullOrWhiteSpace(_bootstrap.DeviceId))
            request.Headers.TryAddWithoutValidation("x-hg-launcher-device-id", _bootstrap.DeviceId);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _telemetry?.Log(TelemetryLevel.Warning,
                $"[native-icon] {LiveGameContentResolver.BatchProxyPath} returned {(int)response.StatusCode}.");
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var parsed = JsonSerializer.Deserialize(json, GameContentJsonContext.Default.NativeProxyResponseEnvelope);
            if (parsed?.ProxyResponses is null) return null;

            NativeGameIconResponse? found = null;
            foreach (var rsp in parsed.ProxyResponses)
            {
                if (!string.Equals(rsp.Kind, GetGameIconKind, StringComparison.Ordinal)) continue;
                if (found is not null)
                {
                    // 对应 0x1403D78A2：重复的 get_game_icon 响应按异常处理，避免覆盖有效缓存。
                    return null;
                }

                found = rsp.GameIcon;
            }

            return found?.Result;
        }
        catch (JsonException ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning, "[native-icon] batch_proxy returned invalid JSON.", ex);
            return null;
        }
    }

    private async Task<(bool Changed, PendingCleanup? Cleanup)> ApplyRemoteIconAsync(
        GameIconTarget target,
        Uri uri,
        string? fallbackPath,
        CancellationToken cancellationToken)
    {
        var normalizedUrl = uri.AbsoluteUri;
        CachedIconEntry? existing;
        string? appliedUrl;
        lock (_stateGate)
        {
            _cache.TryGetValue(target.Uuid, out existing);
            _appliedUrls.TryGetValue(target.Uuid, out appliedUrl);
        }

        var existingValid = existing is not null && File.Exists(LongPath.Io(existing.FilePath));
        var fallbackExists = !string.IsNullOrWhiteSpace(fallbackPath) && File.Exists(LongPath.Io(fallbackPath));

        // 对应 0x1401BAAA0：当前有效图标（远程缓存或本地回退图标）存在且 URL 与上次已应用一致时跳过下载。
        if ((existingValid || fallbackExists) &&
            string.Equals(appliedUrl, normalizedUrl, StringComparison.Ordinal))
        {
            return (false, null);
        }

        DurableFile.EnsureDirectory(_cacheDirectory);
        DurableFile.EnsureDirectory(_tempDirectory);

        var (timestampDigits, tempPath, partPath, finalPath) = AllocateUniquePaths(target.Uuid);

        try
        {
            var downloaded = await DownloadIcoWithRetryAsync(uri, partPath, tempPath, cancellationToken)
                .ConfigureAwait(false);
            if (!downloaded || !IcoValidator.IsValidIcoFile(tempPath))
            {
                _telemetry?.Log(TelemetryLevel.Warning,
                    $"[native-icon] downloaded icon for {target.CanonicalAppCode} was invalid; retaining previous icon.");
                return (false, null);
            }

            // 对应 0x1401B8DE0：新下载的 ICO 与当前有效图标按 64KB 分块逐字节一致时，只记 URL 不重写文件、不触发刷新。
            var currentEffective = existingValid ? existing!.FilePath : (fallbackExists ? fallbackPath : null);
            if (currentEffective is not null && FilesAreByteEqual(tempPath, currentEffective))
            {
                lock (_stateGate)
                {
                    _appliedUrls[target.Uuid] = normalizedUrl;
                }

                return (false, null);
            }

            File.Move(LongPath.Io(tempPath), LongPath.Io(finalPath), overwrite: false);

            lock (_stateGate)
            {
                _cache[target.Uuid] = new CachedIconEntry(finalPath, timestampDigits);
                _appliedUrls[target.Uuid] = normalizedUrl;
            }

            return (true, new PendingCleanup(target.Uuid, finalPath));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning,
                $"[native-icon] failed to apply icon for {target.CanonicalAppCode}; keeping previous icon.", ex);
            return (false, null);
        }
        finally
        {
            // 对应 0x1401BA760：同时清理临时目标与 .part 分片文件。
            DurableFile.TryDelete(tempPath);
            DurableFile.TryDelete(partPath);
        }
    }

    private async Task<bool> DownloadIcoWithRetryAsync(
        Uri uri, string partPath, string tempPath, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DurableFile.TryDelete(partPath);
            DurableFile.TryDelete(tempPath);

            try
            {
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;

                if (response.Content.Headers.ContentLength is > IcoValidator.MaxIcoBytes)
                    return false;

                await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var output = new FileStream(
                    LongPath.Io(partPath), FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 16 * 1024, FileOptions.Asynchronous))
                {
                    var buffer = new byte[16 * 1024];
                    long total = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > IcoValidator.MaxIcoBytes)
                            return false;

                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }

                    output.Flush(flushToDisk: true);
                    if (total <= 0) continue;
                }

                File.Move(LongPath.Io(partPath), LongPath.Io(tempPath), overwrite: true);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                if (attempt == MaxDownloadAttempts)
                    return false;
            }
        }

        return false;
    }

    private bool WithdrawRemoteIcon(string uuid, out PendingCleanup cleanup)
    {
        bool hadCached;
        lock (_stateGate)
        {
            _appliedUrls.Remove(uuid);
            hadCached = _cache.Remove(uuid);
        }

        var hasFilesOnDisk = HasCacheFilesForUuid(uuid);
        cleanup = hadCached || hasFilesOnDisk ? new PendingCleanup(uuid, KeepPath: null) : default;
        return hadCached || hasFilesOnDisk;
    }

    private void LoadCache()
    {
        try
        {
            ClearTempDirectory();

            if (!Directory.Exists(LongPath.Io(_cacheDirectory))) return;

            var best = new Dictionary<string, CachedIconEntry>(StringComparer.OrdinalIgnoreCase);
            var obsolete = new List<string>();

            foreach (var file in Directory.EnumerateFiles(LongPath.Io(_cacheDirectory), "*.ico"))
            {
                var name = Path.GetFileName(file);
                if (!TryParseCacheFileName(name, out var uuid, out var timestampDigits))
                    continue;

                if (!best.TryGetValue(uuid, out var current))
                {
                    best[uuid] = new CachedIconEntry(file, timestampDigits);
                }
                else if (CompareTimestampDigits(timestampDigits, current.TimestampDigits) > 0)
                {
                    obsolete.Add(current.FilePath);
                    best[uuid] = new CachedIconEntry(file, timestampDigits);
                }
                else
                {
                    obsolete.Add(file);
                }
            }

            lock (_stateGate)
            {
                foreach (var (uuid, entry) in best)
                    _cache[uuid] = entry;
            }

            foreach (var file in obsolete)
                DurableFile.TryDelete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _telemetry?.Log(TelemetryLevel.Warning, "[native-icon] cache scan failed.", ex);
        }
    }

    private void ClearTempDirectory()
    {
        var tempIo = LongPath.Io(_tempDirectory);
        if (!Directory.Exists(tempIo)) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(tempIo, "*", SearchOption.AllDirectories))
                DurableFile.TryDelete(file);

            foreach (var dir in Directory.EnumerateDirectories(tempIo))
                DurableFile.TryDeleteDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 残留临时文件清理失败不阻断启动。
        }
    }

    private bool HasCacheFilesForUuid(string uuid)
    {
        try
        {
            if (!Directory.Exists(LongPath.Io(_cacheDirectory))) return false;
            foreach (var file in Directory.EnumerateFiles(LongPath.Io(_cacheDirectory), "*.ico"))
            {
                if (TryParseCacheFileName(Path.GetFileName(file), out var fileUuid, out _) &&
                    string.Equals(fileUuid, uuid, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private bool DeleteCacheFilesForUuid(string uuid, string? keepPath)
    {
        var removed = false;
        try
        {
            if (!Directory.Exists(LongPath.Io(_cacheDirectory))) return false;
            var keepFull = keepPath is null ? null : LongPath.Full(keepPath);

            foreach (var file in Directory.EnumerateFiles(LongPath.Io(_cacheDirectory), "*.ico"))
            {
                if (!TryParseCacheFileName(Path.GetFileName(file), out var fileUuid, out _))
                    continue;
                if (!string.Equals(fileUuid, uuid, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (keepFull is not null &&
                    string.Equals(LongPath.Full(file), keepFull, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (DurableFile.TryDelete(file)) removed = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件可能仍被 Explorer 缓存占用，留待下次扫描清理。
        }

        return removed;
    }

    /// <summary>对应 0x1401BAAA0：从当前毫秒时间戳起递增，直至 tmp、tmp.part 与最终缓存目录均不重名。</summary>
    private (string TimestampDigits, string TempPath, string PartPath, string FinalPath) AllocateUniquePaths(string uuid)
    {
        var candidate = Math.Max(1L, Clock().ToUnixTimeMilliseconds());
        while (true)
        {
            var digits = candidate.ToString(CultureInfo.InvariantCulture);
            var fileName = $"{uuid}_{digits}.ico";
            var tempPath = Path.Combine(_tempDirectory, fileName);
            var partPath = tempPath + ".part";
            var finalPath = Path.Combine(_cacheDirectory, fileName);

            if (!File.Exists(LongPath.Io(tempPath)) &&
                !File.Exists(LongPath.Io(partPath)) &&
                !File.Exists(LongPath.Io(finalPath)))
            {
                return (digits, tempPath, partPath, finalPath);
            }

            candidate++;
        }
    }

    private GameChannel ResolveGameChannel(LauncherRegion publisher)
    {
        if (publisher == LauncherRegion.Global)
            return GameChannel.Gryphline;

        return _bootstrap.Channel == LauncherChannel.Bilibili
            ? GameChannel.Bilibili
            : GameChannel.Official;
    }

    private string? ResolveGameUuid(string appCode, LauncherRegion publisher)
    {
        var wireAppCode = KnownGames.PublisherAppCode(appCode, publisher);
        if (string.IsNullOrWhiteSpace(wireAppCode)) return null;

        var channel = ResolveGameChannel(publisher);
        var regionCode = publisher == LauncherRegion.Global ? "sg" : "cn";
        return GameConfigReader.DeriveUuid(wireAppCode, channel.Channel, regionCode);
    }

    private static List<GameIconTarget> BuildQueryTargets(
        LauncherRegion publisher, GameChannel channel, string regionCode)
    {
        var targets = new List<GameIconTarget>(KnownGames.All.Count);
        foreach (var game in KnownGames.All)
        {
            var wireAppCode = KnownGames.PublisherAppCode(game.AppCode, publisher);
            if (string.IsNullOrWhiteSpace(wireAppCode)) continue;

            if (GameConfigReader.DeriveUuid(wireAppCode, channel.Channel, regionCode) is not { } uuid)
                continue;
            targets.Add(new GameIconTarget(game.AppCode, wireAppCode, uuid));
        }

        return targets;
    }

    internal static bool TryValidateRemoteIconUrl(
        string? rawUrl, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var candidate)) return false;
        if (!string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(candidate.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.IsNullOrEmpty(candidate.Host) || !string.IsNullOrEmpty(candidate.UserInfo)) return false;

        uri = candidate;
        return true;
    }

    /// <summary>对应官方 0x1401BA0D0：按最后一个下划线解析 &lt;id&gt;_&lt;digits&gt;.ico。</summary>
    internal static bool TryParseCacheFileName(string fileName, out string uuid, out string timestampDigits)
    {
        uuid = "";
        timestampDigits = "";

        if (!fileName.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = fileName.AsSpan(0, fileName.Length - 4);
        var separator = stem.LastIndexOf('_');
        if (separator <= 0 || separator >= stem.Length - 1) return false;

        var idSpan = stem[..separator];
        var tsSpan = stem[(separator + 1)..];
        foreach (var c in tsSpan)
        {
            if (c is < '0' or > '9') return false;
        }

        uuid = idSpan.ToString();
        timestampDigits = tsSpan.ToString();
        return true;
    }

    private static int CompareTimestampDigits(string left, string right) =>
        left.Length != right.Length
            ? left.Length.CompareTo(right.Length)
            : string.CompareOrdinal(left, right);

    /// <summary>对应 0x1401B8DE0：按 64KB 分块逐字节比较两个文件内容。</summary>
    private static bool FilesAreByteEqual(string firstPath, string secondPath)
    {
        try
        {
            var firstLength = DurableFile.LengthOf(firstPath);
            var secondLength = DurableFile.LengthOf(secondPath);
            if (firstLength <= 0 || firstLength != secondLength)
                return false;

            using var first = new FileStream(LongPath.Io(firstPath), FileMode.Open, FileAccess.Read, FileShare.Read);
            using var second = new FileStream(LongPath.Io(secondPath), FileMode.Open, FileAccess.Read, FileShare.Read);

            var bufferA = new byte[CompareChunkBytes];
            var bufferB = new byte[CompareChunkBytes];

            while (true)
            {
                var readA = first.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false);
                var readB = second.ReadAtLeast(bufferB, bufferB.Length, throwOnEndOfStream: false);
                if (readA != readB) return false;
                if (readA == 0) return true;
                if (!bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB)))
                    return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _iconsUpdated.Dispose();
        _appIconUpdated.Dispose();
        _refreshGate.Dispose();
    }

    private readonly record struct GameIconTarget(string CanonicalAppCode, string WireAppCode, string Uuid);
}
