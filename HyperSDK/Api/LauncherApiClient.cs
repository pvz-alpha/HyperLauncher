using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HyperSDK.Content;

namespace HyperSDK.Api;

public sealed class LauncherApiClient
{
    public const string BatchProxyPath = "/api/proxy/web/batch_proxy";
    public const string GetKanbanPath = "/api/game/get_kanban";
    public const string GetGameAccountListPath = "/api/game/get_game_account_list";
    public const string GetSurveyPotPath = "/api/game/get_survey_pot";
    public const string GetGamePurchasePath = "/api/game/get_paid_info";

    private const string UserTokenHeader = "x-hg-user-token";
    private const string DeviceIdHeader = "x-hg-launcher-device-id";

    private static readonly MediaTypeHeaderValue JsonContentType = new("application/json");

    private readonly HttpClient _http;

    public LauncherApiClient(HttpClient httpClient, LauncherApiOptions? options = null, IResponseCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        Options = options ?? LauncherApiOptions.Default;
        Options.Validate();

        _http = httpClient;
        Cache = cache ?? new MemoryResponseCache();
    }

    public LauncherApiOptions Options { get; }

    public IResponseCache Cache { get; }

    public LauncherSession? Session { get; set; }

    public bool IsSignedIn => Session?.IsUsable == true;

    internal async Task<NativeProxyResponseEnvelope?> SendNativeBatchAsync(
        NativeProxyEnvelope request, CancellationToken cancellationToken)
    {
        var json = await SendAsync(
            HttpMethod.Post, LiveGameContentResolver.BatchProxyPath,
            JsonSerializer.Serialize(request, GameContentJsonContext.Default.NativeProxyEnvelope),
            useTokenHeader: false, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, GameContentJsonContext.Default.NativeProxyResponseEnvelope);
    }

    public Task<MainContent> GetMainContentAsync(
        string appCode,
        CacheMode cacheMode = CacheMode.Default,
        CancellationToken cancellationToken = default) =>
        GetContentAsync(appCode, ProxyKindNames.MainPageKinds, cacheMode, cancellationToken);

    public async Task<UninstallSurvey?> GetUninstallSurveyAsync(
        string appCode, string channel, string subChannel, string language, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        const string kind = "uninstall_config";

        var envelope = await SendNativeBatchAsync(new NativeProxyEnvelope
        {
            ProxyRequests =
            [
                new NativeProxyRequest
                {
                    Kind = kind,
                    UninstallSurvey = new(new Dictionary<string, UninstallSurveyParams>(StringComparer.Ordinal)
                    {
                        [appCode] = new(appCode, channel, subChannel, language.ToLowerInvariant()),
                    }),
                },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var result = envelope?.ProxyResponses?.FirstOrDefault(static response => response.Kind == kind)
                         ?.UninstallSurvey?.Result?.GetValueOrDefault(appCode);
        return result is { HasConfig: true } ? result : null;
    }

    public async Task<string?> GetProtocolVersionAsync(
        string appCode, string channel, string subChannel, string language, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        const string kind = "get_protocol";
        var result = await SendNativeBatchAsync(new NativeProxyEnvelope
        {
            ProxyRequests =
            [
                new NativeProxyRequest
                {
                    Kind = kind,
                    Protocol = new(appCode, channel, subChannel, language.ToLowerInvariant()),
                },
            ],
        }, cancellationToken).ConfigureAwait(false);
        return result?.ProxyResponses?.FirstOrDefault(static response => response.Kind == kind)?.Protocol?.Protocol?.Version;
    }

    public async Task<VideoDegradationPolicyDto?> GetLauncherSettingAsync(
        string appCode,
        string channel,
        string subChannel,
        string version,
        string targetApp = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        const string kind = "get_launcher_setting";

        var envelope = await SendNativeBatchAsync(new NativeProxyEnvelope
        {
            ProxyRequests =
            [
                new NativeProxyRequest
                {
                    Kind = kind,
                    LauncherSetting = new(appCode, channel, subChannel, version, targetApp),
                },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var policy = envelope?.ProxyResponses
            ?.FirstOrDefault(static response => response.Kind == kind)
            ?.LauncherSetting?.VideoDegradationPolicy;

        return policy is { CpuConfig: not null, GpuConfig: not null } ? policy : null;
    }

    public Task<MainContent> GetMainContentAsync(
        string appCode, string language, CacheMode cacheMode, CancellationToken cancellationToken = default) =>
        GetContentAsync(Options.CommonRequest(appCode) with { Language = language },
            ProxyKindNames.MainPageKinds, cacheMode, cancellationToken);

    internal Task<MainContent> PreloadMainContentAsync(string appCode, string language) =>
        GetContentAsync(Options.CommonRequest(appCode) with { Language = language },
            ProxyKindNames.MainPageKinds, CacheMode.Refresh, CancellationToken.None, includeIdentity: false);

    public Task<MainContent> GetContentAsync(
        string appCode,
        IReadOnlyList<ProxyKind> kinds,
        CacheMode cacheMode = CacheMode.Default,
        CancellationToken cancellationToken = default) =>
        GetContentAsync(Options.CommonRequest(appCode), kinds, cacheMode, cancellationToken);

    private async Task<MainContent> GetContentAsync(
        ProxyCommonRequest common,
        IReadOnlyList<ProxyKind> kinds,
        CacheMode cacheMode,
        CancellationToken cancellationToken,
        bool includeIdentity = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(common.AppCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(common.Language);
        ArgumentNullException.ThrowIfNull(kinds);
        if (kinds.Count == 0) throw new ArgumentException("Request at least one kind.", nameof(kinds));

        var key = ResponseCacheKeys.Content(common, kinds);
        var request = BatchProxyRequest.For(common, kinds);

        var batch = await SendCachedBatchAsync(request, key, cacheMode, cancellationToken, includeIdentity)
            .ConfigureAwait(false);
        if (batch is null) return MainContent.Empty;

        return MainContent.From(batch.Value.Response, batch.Value.FromCache);
    }

    public Task<IReadOnlyList<GameImageEntry>> GetGameImagesAsync(
        IReadOnlyList<string> appCodes,
        CacheMode cacheMode = CacheMode.Default,
        CancellationToken cancellationToken = default) =>
        GetGameImagesAsync(appCodes, Options.Language, cacheMode, cancellationToken);

    public async Task<IReadOnlyList<GameImageEntry>> GetGameImagesAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appCodes);
        if (appCodes.Count == 0) return [];

        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var common = Options.CommonRequest(appCodes[0]) with { Language = language };
        var key = ResponseCacheKeys.GameImageList(appCodes, common);

        var batch = await SendCachedBatchAsync(
            new BatchProxyRequest
            {
                ProxyRequests = [.. appCodes.Select(
                    appCode => ProxyRequest.For(common with { AppCode = appCode }, ProxyKind.GameImage))],
            },
            key,
            cacheMode,
            cancellationToken).ConfigureAwait(false);

        if (batch is null) return [];

        var responses = batch.Value.Response.ProxyResponsesOrEmpty;
        var named = new Dictionary<string, GetGameImageResponse>(responses.Count, StringComparer.Ordinal);
        foreach (var response in responses)
        {
            if (response is { Kind: ProxyKindNames.GameImage, GameImage: { AppCode.Length: > 0 } image })
                named.TryAdd(image.AppCode, image);
        }

        var entries = new List<GameImageEntry>(appCodes.Count);
        for (var i = 0; i < appCodes.Count; i++)
        {
            var appCode = appCodes[i];
            var image = named.GetValueOrDefault(appCode);
            // 官方按序返回，缺失项目可能保留空 appcode 的占位。
            if (image is null && responses.Count == appCodes.Count &&
                responses[i] is { Kind: ProxyKindNames.GameImage, GameImage: { AppCode: null or "" } positional })
            {
                image = positional;
            }

            entries.Add(new GameImageEntry
            {
                AppCode = appCode,
                Image = image,
            });
        }

        return entries;
    }

    public async Task<GetSidebarResponse?> GetSidebarAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.Sidebar], cacheMode, cancellationToken).ConfigureAwait(false)).Sidebar;

    public async Task<IReadOnlyDictionary<string, GameIconEntry>?> GetGameIconsAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appCodes);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        if (appCodes.Count == 0) return new Dictionary<string, GameIconEntry>();

        var common = Options.CommonRequest(appCodes[0]) with { Language = language };
        var entries = new SortedDictionary<string, GameIconRequestParams>(StringComparer.Ordinal);
        foreach (var code in appCodes)
            entries[code] = new(code, common.Language, common.Channel, common.SubChannel, common.Platform);

        var request = new BatchProxyRequest
        {
            ProxyRequests =
            [
                new ProxyRequest { Kind = ProxyKindNames.GameIcon, GameIconRequest = new(entries) },
            ],
        };
        var key = ResponseCacheKeys.GameIconList(entries.Keys, common);
        var batch = await SendCachedBatchAsync(request, key, cacheMode, cancellationToken, includeIdentity: false,
            validate: static response => response.Find(ProxyKindNames.GameIcon)?.GameIcon?.Result is not null)
            .ConfigureAwait(false);
        return batch?.Response.Find(ProxyKindNames.GameIcon)?.GameIcon?.Result;
    }

    public async Task<GetSingleEntResponse?> GetSingleEntAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.SingleEnt], cacheMode, cancellationToken).ConfigureAwait(false)).SingleEnt;

    public async Task<GetMainBackgroundImageResponse?> GetMainBackgroundImageAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.MainBackgroundImage], cacheMode, cancellationToken).ConfigureAwait(false)).MainBackgroundImage;

    public async Task<GetBannerResponse?> GetBannerAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.Banner], cacheMode, cancellationToken).ConfigureAwait(false)).Banner;

    public async Task<GetAnnouncementResponse?> GetAnnouncementAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.Announcement], cacheMode, cancellationToken).ConfigureAwait(false)).Announcement;

    public async Task<GetUrlConfigResponse?> GetUrlConfigAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.UrlConfig], cacheMode, cancellationToken).ConfigureAwait(false)).UrlConfig;

    public async Task<GetGameImageResponse?> GetGameImageAsync(string appCode, CacheMode cacheMode = CacheMode.Default, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(appCode, [ProxyKind.GameImage], cacheMode, cancellationToken).ConfigureAwait(false)).GameImage;

    public async Task<BatchProxyResponse> SendBatchAsync(BatchProxyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var json = await PostBatchAsync(request, cancellationToken).ConfigureAwait(false);
        return Deserialize(json, BatchProxyPath);
    }

    public async Task<GetKanbanResponse> GetKanbanAsync(GetKanbanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.GameAppCode);

        var token = RequireToken(GetKanbanPath);
        var query = BuildQuery(
            ("game_appcode", request.GameAppCode),
            ("token", token),
            ("uid", request.Uid),
            ("role_id", request.RoleId));

        var json = await SendAsync(HttpMethod.Get, GetKanbanPath + query, content: null, useTokenHeader: false, cancellationToken)
            .ConfigureAwait(false);

        return Deserialize(json, ApiJsonContext.Default.GetKanbanResponse, GetKanbanPath);
    }

    public async Task<IReadOnlyList<GameAccount>> GetGameAccountListAsync(string gameAppCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameAppCode);

        var token = RequireToken(GetGameAccountListPath);
        var query = BuildQuery(("game_appcode", gameAppCode), ("token", token));

        var json = await SendAsync(HttpMethod.Get, GetGameAccountListPath + query, content: null, useTokenHeader: false, cancellationToken)
            .ConfigureAwait(false);

        return Deserialize(json, ApiJsonContext.Default.GetGameAccountListResponse, GetGameAccountListPath)
            .GameAccountsOrEmpty;
    }

    public async Task<GamePurchaseStatus> GetGamePurchaseAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        if (Options.Region != Models.LauncherRegion.China)
            throw new NotSupportedException("This purchase API is available for Hypergryph accounts.");
        var token = RequireToken(GetGamePurchasePath);
        var query = BuildQuery(("appcode", appCode), ("token", token));
        var json = await SendAsync(HttpMethod.Get, GetGamePurchasePath + query, content: null, useTokenHeader: false,
            cancellationToken).ConfigureAwait(false);
        return Deserialize(json, ApiJsonContext.Default.GamePurchaseStatus, GetGamePurchasePath);
    }

    public async Task<GetSurveyPotResponse> GetSurveyPotAsync(string appCode, long lastTime = 0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appCode);

        RequireToken(GetSurveyPotPath);
        var query = BuildQuery(
            ("appcode", appCode),
            ("last_time", lastTime.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var json = await SendAsync(HttpMethod.Get, GetSurveyPotPath + query, content: null, useTokenHeader: true, cancellationToken)
            .ConfigureAwait(false);

        return Deserialize(json, ApiJsonContext.Default.GetSurveyPotResponse, GetSurveyPotPath);
    }

    private async Task<(BatchProxyResponse Response, bool FromCache)?> SendCachedBatchAsync(
        BatchProxyRequest request,
        string cacheKey,
        CacheMode cacheMode,
        CancellationToken cancellationToken,
        bool includeIdentity = true,
        Func<BatchProxyResponse, bool>? validate = null)
    {
        if (cacheMode is CacheMode.Default or CacheMode.CacheOnly)
        {
            var cached = await TryReadBatchCacheAsync(cacheKey, cancellationToken).ConfigureAwait(false);
            if (cached is not null && validate?.Invoke(cached) is not false) return (cached, true);
            if (cacheMode is CacheMode.CacheOnly) return null;
        }

        string json;
        BatchProxyResponse response;
        try
        {
            json = await PostBatchAsync(request, cancellationToken, includeIdentity).ConfigureAwait(false);
            response = ParseBatch(json);
            if (validate?.Invoke(response) is false)
                throw LauncherApiException.InvalidResponse(BatchProxyPath, new JsonException("Missing batch item result."));
        }
        catch (LauncherApiException) when (cacheMode is CacheMode.Refresh)
        {
            var stale = await TryReadBatchCacheAsync(cacheKey, cancellationToken).ConfigureAwait(false);
            if (stale is null || validate?.Invoke(stale) is false) throw;
            return (stale, true);
        }

        if (cacheMode is not CacheMode.Bypass)
        {
            await TryWriteCacheAsync(cacheKey, json, cancellationToken).ConfigureAwait(false);
        }

        return (response, false);
    }

    private async ValueTask<BatchProxyResponse?> TryReadBatchCacheAsync(string key, CancellationToken cancellationToken)
    {
        var json = await TryReadCacheAsync(key, cancellationToken).ConfigureAwait(false);
        if (json is null) return null;
        try { return ParseBatch(json); }
        catch (LauncherApiException) { return null; }
    }

    private static BatchProxyResponse ParseBatch(string json)
    {
        var response = Deserialize(json, BatchProxyPath);
        return response.ProxyResponses is not null
            ? response
            : throw LauncherApiException.InvalidResponse(BatchProxyPath, new JsonException("Missing proxy_rsps."));
    }

    private Task<string> PostBatchAsync(
        BatchProxyRequest request, CancellationToken cancellationToken, bool includeIdentity = true)
    {
        var body = JsonSerializer.Serialize(request, ApiJsonContext.Default.BatchProxyRequest);
        return SendAsync(HttpMethod.Post, BatchProxyPath, body, includeIdentity, cancellationToken);
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string pathAndQuery,
        string? content,
        bool useTokenHeader,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(Options.BaseAddress, pathAndQuery);
        var endpoint = $"{method.Method} {uri.AbsolutePath}";
        // 这些接口通过查询参数传递令牌，错误响应和底层异常可能回显完整请求。
        var redactDetails = uri.AbsolutePath is GetKanbanPath or GetGameAccountListPath or GetGamePurchasePath;

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LauncherApiException failure;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(Options.RequestTimeout);
                try
                {
                    using var request = BuildRequest(method, uri, content, useTokenHeader);
                    using var response = await _http
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                        .ConfigureAwait(false);

                    var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

                    var envelope = !response.IsSuccessStatusCode || MightBeErrorEnvelope(body)
                        ? TryReadEnvelope(body)
                        : null;
                    if (response.IsSuccessStatusCode && envelope is not { IsError: true }) return body;

                    if (redactDetails && envelope is not null)
                        envelope = new ApiErrorEnvelope { Code = envelope.Code };

                    failure = LauncherApiException.FromEnvelope(envelope, response.StatusCode, endpoint);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = LauncherApiException.Timeout(endpoint, Options.RequestTimeout);
                }
                catch (HttpRequestException ex)
                {
                    failure = LauncherApiException.Transport(endpoint, redactDetails ? null : ex);
                }
                catch (IOException ex)
                {
                    failure = LauncherApiException.Transport(endpoint, redactDetails ? null : ex);
                }
            }

            if (!failure.IsTransient || attempt >= Options.MaxRetryAttempts) throw failure;

            await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
        }
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, Uri uri, string? content, bool useTokenHeader)
    {
        var request = new HttpRequestMessage(method, uri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (content is not null)
        {
            var payload = new StringContent(content, Encoding.UTF8);
            payload.Headers.ContentType = JsonContentType;
            request.Content = payload;
        }

        if (useTokenHeader && Session?.Token is { Length: > 0 } token)
        {
            request.Headers.TryAddWithoutValidation(UserTokenHeader, token);
        }

        if (useTokenHeader && Options.DeviceId is { Length: > 0 } deviceId)
        {
            request.Headers.TryAddWithoutValidation(DeviceIdHeader, deviceId);
        }

        return request;
    }

    private TimeSpan BackoffDelay(int attempt)
    {
        var scale = Math.Pow(2, Math.Min(attempt, 8));
        var delay = Options.RetryBaseDelay * scale;
        if (delay > Options.RetryMaxDelay) delay = Options.RetryMaxDelay;

        return delay * (0.5 + Random.Shared.NextDouble());
    }

    private string RequireToken(string endpoint)
    {
        var session = Session;
        if (session is null || !session.IsUsable) throw LauncherApiException.SignInRequired(endpoint);

        return session.Token;
    }

    private async ValueTask<string?> TryReadCacheAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return await Cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {

            return null;
        }
    }

    private async ValueTask TryWriteCacheAsync(string key, string payload, CancellationToken cancellationToken)
    {
        try
        {
            await Cache.SetAsync(key, payload, Options.CacheTimeToLive, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {

        }
    }

    private static BatchProxyResponse Deserialize(string json, string endpoint) =>
        Deserialize(json, ApiJsonContext.Default.BatchProxyResponse, endpoint);

    private static T Deserialize<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, string endpoint)
        where T : new()
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo) ?? new T();
        }
        catch (JsonException ex)
        {
            throw LauncherApiException.InvalidResponse(endpoint, ex);
        }
    }

    private static ApiErrorEnvelope? TryReadEnvelope(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;

        try
        {
            return JsonSerializer.Deserialize(body, ApiJsonContext.Default.ApiErrorEnvelope);
        }
        catch (JsonException)
        {

            return null;
        }
    }

    private static bool MightBeErrorEnvelope(string body) =>
        body.Contains("\"reason\"", StringComparison.Ordinal) &&
        body.Contains("\"code\"", StringComparison.Ordinal);

    private static string BuildQuery(params ReadOnlySpan<(string Name, string? Value)> parameters)
    {
        var query = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (string.IsNullOrEmpty(value)) continue;

            query.Append(query.Length == 0 ? '?' : '&')
                 .Append(Uri.EscapeDataString(name))
                 .Append('=')
                 .Append(Uri.EscapeDataString(value));
        }

        return query.ToString();
    }
}
