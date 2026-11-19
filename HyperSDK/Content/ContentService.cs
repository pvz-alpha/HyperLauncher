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

    private readonly LauncherApiClient _api;
    private readonly StateSignal<MainContent?> _content = new(null);
    private readonly StateSignal<ContentUpdate> _updates = new(new(string.Empty, null));
    private readonly ConcurrentDictionary<string, Lazy<Task<MainContent>>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRevalidated = new(StringComparer.Ordinal);
    private readonly Lock _publishLock = new();

    private string _selectedAppCode = "";
    private string _publishedAppCode = "";

    public ContentService(LauncherApiClient apiClient)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        _api = apiClient;
    }

    public IObservable<MainContent?> Content => _content.AsObservable();

    public IObservable<ContentUpdate> Updates => _updates.AsObservable();

    public MainContent? CurrentContent => _content.Value;

    public ContentUpdate CurrentUpdate => _updates.Value;

    public async Task<MainContent?> LoadAsync(string appCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(appCode)) return CurrentContent;

        cancellationToken.ThrowIfCancellationRequested();

        var previous = Interlocked.Exchange(ref _selectedAppCode, appCode);
        if (!string.Equals(previous, appCode, StringComparison.Ordinal))
        {
            lock (_publishLock)
            {
                if (string.Equals(Volatile.Read(ref _selectedAppCode), appCode, StringComparison.Ordinal) &&
                    !string.Equals(_publishedAppCode, appCode, StringComparison.Ordinal))
                {
                    _publishedAppCode = "";
                    _updates.OnNext(new ContentUpdate(appCode, null));
                    _content.OnNext(null);
                }
            }
        }

        var cached = await ReadCacheAsync(appCode, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            Publish(appCode, cached);
            if (ShouldRevalidate(appCode)) _ = FetchAsync(appCode, CancellationToken.None);
            return cached;
        }

        return await FetchAsync(appCode, cancellationToken).ConfigureAwait(false);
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

    public void Dispose()
    {
        _updates.Dispose();
        _content.Dispose();
    }

    private async Task<MainContent?> ReadCacheAsync(string appCode, CancellationToken cancellationToken)
    {
        try
        {
            var cached = await _api
                .GetMainContentAsync(appCode, CacheMode.CacheOnly, cancellationToken)
                .ConfigureAwait(false);

            return cached.FromCache ? cached : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[content] cache read failed for {appCode} ({Describe(ex)}).");
            return null;
        }
    }

    private async Task<MainContent?> FetchAsync(string appCode, CancellationToken cancellationToken)
    {
        var pending = _inFlight.GetOrAdd(
            appCode,
            static (code, self) => new Lazy<Task<MainContent>>(
                () => self.RunFetchAsync(code),
                LazyThreadSafetyMode.ExecutionAndPublication),
            this);

        try
        {
            return await pending.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {

            return CurrentContent;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[content] load failed for {appCode} ({Describe(ex)}).");
            return CurrentContent ?? MainContent.Empty;
        }
    }

    private async Task<MainContent> RunFetchAsync(string appCode)
    {
        _lastRevalidated[appCode] = DateTimeOffset.UtcNow;

        try
        {
            MainContent content;
            try
            {
                content = await _api
                    .GetMainContentAsync(appCode, CacheMode.Refresh, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {

                Trace.WriteLine($"[content] refresh failed for {appCode} ({Describe(ex)}); serving empty.");
                content = MainContent.Empty;
            }

            Publish(appCode, content);
            return content;
        }
        finally
        {
            _inFlight.TryRemove(appCode, out _);
        }
    }

    private bool ShouldRevalidate(string appCode) =>
        !_lastRevalidated.TryGetValue(appCode, out var last) ||
        DateTimeOffset.UtcNow - last >= RevalidateThrottle;

    private void Publish(string appCode, MainContent content)
    {
        lock (_publishLock)
        {

            if (!string.Equals(Volatile.Read(ref _selectedAppCode), appCode, StringComparison.Ordinal)) return;

            if (string.Equals(_publishedAppCode, appCode, StringComparison.Ordinal) &&
                IsEmpty(content) &&
                _content.Value is { } current &&
                !IsEmpty(current))
            {
                return;
            }

            _publishedAppCode = appCode;
            _updates.OnNext(new ContentUpdate(appCode, content));
            _content.OnNext(content);
        }
    }

    private static bool IsEmpty(MainContent content) =>
        content.Sidebar is null &&
        content.SingleEnt is null &&
        content.MainBackgroundImage is null &&
        content.Banner is null &&
        content.Announcement is null &&
        content.UrlConfig is null &&
        content.GameImage is null;

    private static string Describe(Exception ex) =>
        ex is LauncherApiException api ? $"{api.Reason} {api.Code}" : ex.GetType().Name;
}
