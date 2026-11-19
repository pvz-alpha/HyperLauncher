using System.Collections.Concurrent;
using System.Diagnostics;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;

namespace HyperSDK.Content;

/// <summary>
/// 主页内容门面，协调生产 API、响应缓存和媒体缓存，并通过带 AppCode 的更新流避免异步切换串台。
/// </summary>
public sealed class ContentService : IContentService, IDisposable
{

    private static readonly TimeSpan RevalidateThrottle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PreloadFreshness = TimeSpan.FromMinutes(5);
    private readonly LauncherApiClient _api;
    private readonly StateSignal<MainContent?> _content = new(null);
    private readonly StateSignal<ContentUpdate> _updates = new(new("", "", null));
    private readonly ConcurrentDictionary<ContentKey, Lazy<Task<MainContent?>>> _inFlight = new();
    private readonly ConcurrentDictionary<ContentKey, DateTimeOffset> _lastRevalidated = new();
    private readonly Lock _publishLock = new();

    private ContentKey _selected;
    private bool _disposed;

    private readonly record struct ContentKey(string AppCode, string Language);

    public ContentService(LauncherApiClient apiClient)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        _api = apiClient;
    }

    public IObservable<MainContent?> Content => _content.AsObservable();

    public IObservable<ContentUpdate> Updates => _updates.AsObservable();

    public MainContent? CurrentContent => _content.Value;

    public ContentUpdate CurrentUpdate => _updates.Value;

    public async Task<MainContent?> LoadAsync(
        string appCode, string language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = new ContentKey(appCode, language.ToLowerInvariant());
        lock (_publishLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return null;
            if (_selected != key)
            {
                _selected = key;
                _updates.OnNext(new(appCode, key.Language, null));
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
        var key = new ContentKey(appCode, language.ToLowerInvariant());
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
        var key = new ContentKey(appCode, language.ToLowerInvariant());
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
            return await _api.GetGameImagesAsync(appCodes, language, cacheMode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LauncherApiException ex)
        {
            Trace.WriteLine($"[content] all-games artwork unavailable ({Describe(ex)}).");
            return [];
        }
    }

    public async Task<GetKanbanResponse?> LoadDashboardAsync(
        string appCode,
        GameAccount? account = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(appCode) || !_api.IsSignedIn) return null;

        try
        {
            return await _api
                .GetKanbanAsync(
                    new GetKanbanRequest
                    {
                        GameAppCode = appCode,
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
        if (string.IsNullOrEmpty(appCode) || !_api.IsSignedIn) return [];

        try
        {
            return await _api.GetGameAccountListAsync(appCode, cancellationToken).ConfigureAwait(false);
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
        if (string.IsNullOrEmpty(appCode) || !_api.IsSignedIn) return null;

        try
        {
            return await _api.GetSurveyPotAsync(appCode, lastTime, cancellationToken).ConfigureAwait(false);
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
            var cached = await _api.GetMainContentAsync(key.AppCode, key.Language, CacheMode.CacheOnly, cancellationToken)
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
            var fetch = preload
                ? _api.PreloadMainContentAsync(key.AppCode, key.Language)
                : _api.GetMainContentAsync(key.AppCode, key.Language, CacheMode.Refresh);
            var content = await fetch
                .ConfigureAwait(false);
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
        lock (_publishLock)
        {
            if (_disposed || _selected != key) return;
            if (content.FromCache && _updates.Value.Content is not null) return;

            _updates.OnNext(new(key.AppCode, key.Language, content));
            _content.OnNext(content);
        }
    }

    private static string Describe(Exception ex) =>
        ex is LauncherApiException api ? $"{api.Reason} {api.Code}" : ex.GetType().Name;
}
