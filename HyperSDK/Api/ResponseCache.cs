using System.Collections.Concurrent;

namespace HyperSDK.Api;

/// <summary>缓存启动器接口的原始 JSON 响应。</summary>
public interface IResponseCache
{

    /// <summary>读取未过期的缓存载荷。</summary>
    ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>按有效期写入缓存载荷。</summary>
    ValueTask SetAsync(string key, string payload, TimeSpan timeToLive, CancellationToken cancellationToken = default);

    /// <summary>删除指定缓存项。</summary>
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>清空全部接口响应缓存。</summary>
    ValueTask ClearAsync(CancellationToken cancellationToken = default);
}

public static class ResponseCacheKeys
{

    public static readonly TimeSpan DefaultTimeToLive = TimeSpan.FromDays(7);

    public static string MainContent(ProxyCommonRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return $"main_{request.AppCode}+{request.Language}+{request.SubChannel}";
    }

    public static string Content(ProxyCommonRequest request, IReadOnlyList<ProxyKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(kinds);

        return IsOfficialMainPageSet(kinds)
            ? MainContent(request)
            : $"{MainContent(request)}+{string.Join(',', kinds.Order().Select(CacheKindName))}";
    }

    // 新旧轮播和公告响应都可读取，保留旧缓存键以支持离线升级。
    private static string CacheKindName(ProxyKind kind) => kind switch
    {
        ProxyKind.Banner => ProxyKindNames.Banner,
        ProxyKind.Announcement => ProxyKindNames.Announcement,
        _ => ProxyKindNames.ToWire(kind),
    };

    private static bool IsOfficialMainPageSet(IReadOnlyList<ProxyKind> kinds)
    {
        var official = ProxyKindNames.MainPageKinds;
        if (kinds.Count != official.Length) return false;

        foreach (var kind in official)
        {
            if (!kinds.Contains(kind)) return false;
        }

        return true;
    }

    public static string GameImageList(IEnumerable<string> appCodes, ProxyCommonRequest request)
    {
        ArgumentNullException.ThrowIfNull(appCodes);
        ArgumentNullException.ThrowIfNull(request);
        return $"game_image_list+{string.Join(',', appCodes)}+{request.Language}+{request.SubChannel}";
    }

    internal static string GameIconList(IEnumerable<string> appCodes, ProxyCommonRequest request) =>
        $"game_icon_list+{string.Join(',', appCodes)}+{request.Language}+{request.Channel}+{request.SubChannel}";
}

public sealed class MemoryResponseCache(TimeProvider? timeProvider = null) : IResponseCache
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public int Count => _entries.Count;

    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_entries.TryGetValue(key, out var entry)) return ValueTask.FromResult<string?>(null);

        if (entry.ExpiresAt <= _time.GetUtcNow())
        {
            // 按原条目精确移除，避免覆盖并发写入的新鲜缓存。
            _entries.TryRemove(KeyValuePair.Create(key, entry));
            return ValueTask.FromResult<string?>(null);
        }

        return ValueTask.FromResult<string?>(entry.Payload);
    }

    public ValueTask SetAsync(string key, string payload, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(payload);
        cancellationToken.ThrowIfCancellationRequested();

        if (timeToLive <= TimeSpan.Zero) return ValueTask.CompletedTask;

        _entries[key] = new Entry(payload, _time.GetUtcNow() + timeToLive);
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();
        _entries.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _entries.Clear();
        return ValueTask.CompletedTask;
    }

    private readonly record struct Entry(string Payload, DateTimeOffset ExpiresAt);
}

public sealed class NullResponseCache : IResponseCache
{
    public static readonly NullResponseCache Instance = new();

    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(null);

    public ValueTask SetAsync(string key, string payload, TimeSpan timeToLive, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public ValueTask ClearAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

public enum CacheMode
{

    Default,

    Refresh,

    CacheOnly,

    Bypass,
}
