using System.Collections.Concurrent;
using System.Diagnostics;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperSDK.Content;

/// <summary>
/// 主页内容门面，协调生产 API、响应缓存和媒体缓存，并通过带 AppCode 的更新流避免异步切换串台。
/// </summary>
public sealed class ContentService : IContentService, IDisposable
{

    private static readonly TimeSpan RevalidateThrottle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PreloadFreshness = TimeSpan.FromMinutes(5);
    private readonly LauncherApiClient _api;
    private readonly LauncherApiClient? _globalApi;
    private readonly ISettingsService? _settings;
    private readonly StateSignal<MainContent?> _content = new(null);
    private readonly StateSignal<ContentUpdate> _updates = new(new("", "", null));
    private readonly ConcurrentDictionary<ContentKey, Lazy<Task<MainContent?>>> _inFlight = new();
    private readonly ConcurrentDictionary<ContentKey, DateTimeOffset> _lastRevalidated = new();
    private readonly Lock _publishLock = new();

    private ContentKey _selected;
    private bool _disposed;

    private readonly record struct ContentKey(string AppCode, string Language, LauncherRegion Publisher);

    public ContentService(LauncherApiClient apiClient, ISettingsService? settings = null, LauncherApiClient? globalApi = null)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        _api = apiClient;
        _globalApi = globalApi;
        _settings = settings;
    }

    private LauncherRegion Publisher => _globalApi is not null && _settings is not null
        ? _settings.Launcher.Publisher
        : _api.Options.Region;

    private LauncherApiClient ApiFor(LauncherRegion publisher) =>
        publisher == LauncherRegion.Global ? _globalApi ?? _api : _api;

    public IObservable<MainContent?> Content => _content.AsObservable();

    public IObservable<ContentUpdate> Updates => _updates.AsObservable();

    public MainContent? CurrentContent => _content.Value;

    public ContentUpdate CurrentUpdate => _updates.Value;

    public async Task<MainContent?> LoadAsync(
        string appCode, string language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = new ContentKey(appCode, language.ToLowerInvariant(), Publisher);
        lock (_publishLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return null;
            if (_selected != key)
            {
                _selected = key;
                _updates.OnNext(new(appCode, key.Language, null, key.Publisher));
                _content.OnNext(null);
            }
        }

        if (string.IsNullOrEmpty(appCode)) return null;
        var cached = await ReadCacheAsync(key, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            Publish(key, cached);
            if (ShouldRevalidate(key, RevalidateThrottle)) _ = Fetch(key);
            return cached;
        }

        return await Fetch(key).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task RefreshAsync(string appCode, string language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = new ContentKey(appCode, language.ToLowerInvariant(), Publisher);
        lock (_publishLock)
        {
            if (_disposed || _selected != key || appCode.Length == 0 || !ShouldRevalidate(key, RevalidateThrottle))
                return Task.CompletedTask;
        }

        return Fetch(key).WaitAsync(cancellationToken);
    }

    public async Task<MainContent?> PreloadAsync(
        string appCode, string language, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(appCode)) return null;
        var key = new ContentKey(appCode, language.ToLowerInvariant(), Publisher);
        var cached = await ReadCacheAsync(key, cancellationToken).ConfigureAwait(false);
        if (cached is not null && !ShouldRevalidate(key, PreloadFreshness)) return cached;
        return await Fetch(key, preload: true).WaitAsync(cancellationToken).ConfigureAwait(false) ?? cached;
    }

    public async Task<IReadOnlyList<GameImageEntry>> LoadGameImagesAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var publisher = Publisher;
            var api = ApiFor(publisher);
            var wireIds = appCodes.Select(code => KnownGames.PublisherAppCode(code, publisher)).OfType<string>().ToArray();
            if (wireIds.Length == 0) return [];
            var entries = await api.GetGameImagesAsync(wireIds, language, cacheMode, cancellationToken).ConfigureAwait(false);
            return [.. entries.Select(entry => entry with { AppCode = KnownGames.ByAppCode(entry.AppCode)?.AppCode ?? entry.AppCode })];
        }
        catch (LauncherApiException ex)
        {
            Trace.WriteLine($"[content] all-games artwork unavailable ({Describe(ex)}).");
            return [];
        }
    }

    public async Task<IReadOnlyDictionary<string, Uri>?> LoadGameIconsAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var publisher = Publisher;
            var wireIds = appCodes.Select(code => KnownGames.PublisherAppCode(code, publisher)).OfType<string>().ToArray();
            var entries = await ApiFor(publisher).GetGameIconsAsync(wireIds, language, cacheMode, cancellationToken)
                .ConfigureAwait(false);
            if (entries is null) return null;

            var icons = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (var wireId in wireIds)
            {
                var url = LauncherImageSet.ToUri(entries.GetValueOrDefault(wireId)?.WebIcon);
                if (url?.Scheme is "http" or "https")
                    icons[KnownGames.ByAppCode(wireId)?.AppCode ?? wireId] = url;
            }
            return icons;
        }
        catch (LauncherApiException ex)
        {
            Trace.WriteLine($"[content] game rail icons unavailable ({Describe(ex)}).");
            return null;
        }
    }

    public async Task<GetKanbanResponse?> LoadDashboardAsync(
        string appCode,
        GameAccount? account = null,
        CancellationToken cancellationToken = default)
    {
        var publisher = Publisher;
        var api = ApiFor(publisher);
        var wireCode = KnownGames.PublisherAppCode(appCode, publisher);
        if (string.IsNullOrEmpty(wireCode) || !api.IsSignedIn) return null;

        try
        {
            return await api
                .GetKanbanAsync(
                    new GetKanbanRequest
                    {
                        GameAppCode = wireCode,
                        Uid = account?.Uid,
                        RoleId = account?.RoleId,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[content] dashboard unavailable for {appCode} ({Describe(ex)}).");
            return null;
        }
    }

    public async Task<IReadOnlyList<GameAccount>?> LoadGameAccountsAsync(
        string appCode,
        CancellationToken cancellationToken = default)
    {
        var publisher = Publisher;
        var api = ApiFor(publisher);
        var wireCode = KnownGames.PublisherAppCode(appCode, publisher);
        if (string.IsNullOrEmpty(wireCode) || !api.IsSignedIn) return [];

        try
        {
            return await api.GetGameAccountListAsync(wireCode, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {

            Trace.WriteLine($"[content] role list unavailable for {appCode} ({Describe(ex)}).");
            return null;
        }
    }

    public async Task<GetSurveyPotResponse?> LoadSurveyAsync(
        string appCode, long lastTime, CancellationToken cancellationToken = default)
    {
        var publisher = Publisher;
        var api = ApiFor(publisher);
        var wireCode = KnownGames.PublisherAppCode(appCode, publisher);
        if (string.IsNullOrEmpty(wireCode) || !api.IsSignedIn) return null;

        try
        {
            return await api.GetSurveyPotAsync(wireCode, lastTime, cancellationToken).ConfigureAwait(false);
        }
        catch (LauncherApiException ex)
        {
            Trace.WriteLine($"[content] survey unavailable for {appCode} ({Describe(ex)}).");
            return null;
        }
    }

    public void Dispose()
    {
        lock (_publishLock)
        {
            if (_disposed) return;
            _disposed = true;
            _updates.Dispose();
            _content.Dispose();
        }
    }

    private async Task<MainContent?> ReadCacheAsync(ContentKey key, CancellationToken cancellationToken)
    {
        try
        {
            var wireCode = KnownGames.PublisherAppCode(key.AppCode, key.Publisher);
            if (wireCode is null) return null;
            var cached = await ApiFor(key.Publisher).GetMainContentAsync(wireCode, key.Language, CacheMode.CacheOnly, cancellationToken)
                .ConfigureAwait(false);
            return cached.FromCache ? cached : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[content] cache read failed for {key.AppCode} ({Describe(ex)}).");
            return null;
        }
    }

    // 页面和悬停共用请求。离开控件只取消等待，已发出的请求仍可填充响应缓存。
    private Task<MainContent?> Fetch(ContentKey key, bool preload = false) =>
        _inFlight.GetOrAdd(
            key,
            static (request, state) => new Lazy<Task<MainContent?>>(
                () => state.Service.RunFetchAsync(request, state.Preload), LazyThreadSafetyMode.ExecutionAndPublication),
            (Service: this, Preload: preload)).Value;

    private async Task<MainContent?> RunFetchAsync(ContentKey key, bool preload)
    {
        _lastRevalidated[key] = DateTimeOffset.UtcNow;

        try
        {
            var wireCode = KnownGames.PublisherAppCode(key.AppCode, key.Publisher);
            if (wireCode is null) return null;
            var api = ApiFor(key.Publisher);
            var content = await (preload
                ? api.PreloadMainContentAsync(wireCode, key.Language)
                : api.GetMainContentAsync(wireCode, key.Language, CacheMode.Refresh)).ConfigureAwait(false);
            Publish(key, content);
            return content;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[content] refresh failed for {key.AppCode} ({Describe(ex)}).");
            return null;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private bool ShouldRevalidate(ContentKey key, TimeSpan interval) =>
        !_lastRevalidated.TryGetValue(key, out var last) || DateTimeOffset.UtcNow - last >= interval;

    private void Publish(ContentKey key, MainContent content)
    {
        if (key.Publisher != Publisher) return;
        lock (_publishLock)
        {
            if (_disposed || _selected != key) return;
            if (content.FromCache && _updates.Value.Content is not null) return;

            _updates.OnNext(new(key.AppCode, key.Language, content, key.Publisher));
            _content.OnNext(content);
        }
    }

    private static string Describe(Exception ex) =>
        ex is LauncherApiException api ? $"{api.Reason} {api.Code}" : ex.GetType().Name;
}
