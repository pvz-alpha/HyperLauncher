using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperSDK.Session;

internal sealed class AccountApiClient
{
    private const int TokenExpiredStatus = 3;
    private static readonly Uri ChinaBaseAddress = new("https://as.hypergryph.com");
    private static readonly Uri GlobalBaseAddress = new("https://as.gryphline.com");

    private readonly HttpClient _http;
    private readonly BootstrapContext _context;
    private Uri BaseAddress => _context.Region == LauncherRegion.Global ? GlobalBaseAddress : ChinaBaseAddress;

    public AccountApiClient(HttpClient http, BootstrapContext context)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(context);

        _http = http;
        _context = context;
    }

    public async Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        AccountSecurityVerifier? verify,
        CancellationToken cancellationToken)
    {
        EnsureChinaRegion();

        var response = await PostWithVerificationAsync(
                "/general/v1/send_phone_code",
                proof => new SendPhoneCodeRequest { Phone = phone, Captcha = proof },
                AccountJsonContext.Default.SendPhoneCodeRequest,
                AccountJsonContext.Default.PhoneCodeResponse,
                verify,
                cancellationToken)
            .ConfigureAwait(false);

        var requiresVerification = response.HasSecurityVerification;
        if (!requiresVerification || verify is not null)
            ThrowIfRejected(response);

        return new PhoneCodeResult
        {
            Sent = !requiresVerification,
            RequiresSecurityVerification = requiresVerification,
        };
    }

    public async Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        AccountSecurityVerifier? verify,
        CancellationToken cancellationToken)
    {
        if (_context.Region == LauncherRegion.Global)
        {
            var emailResponse = await PostWithVerificationAsync(
                    "/user/auth/v1/token_by_email_password",
                    proof => new EmailLoginRequest { Email = phone, Password = password, Captcha = proof?.Geetest4 },
                    AccountJsonContext.Default.EmailLoginRequest,
                    AccountJsonContext.Default.AccountLoginResponse,
                    verify,
                    cancellationToken)
                .ConfigureAwait(false);
            return await ReadUserAsync(emailResponse, null, cancellationToken, phone).ConfigureAwait(false);
        }

        var response = await PostWithVerificationAsync(
                "/user/auth/v1/token_by_phone_password",
                proof => new PasswordLoginRequest { Phone = phone, Password = password, Captcha = proof },
                AccountJsonContext.Default.PasswordLoginRequest,
                AccountJsonContext.Default.AccountLoginResponse,
                verify,
                cancellationToken)
            .ConfigureAwait(false);

        return await ReadUserAsync(response, phone, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        AccountSecurityVerifier? verify,
        CancellationToken cancellationToken)
    {
        EnsureChinaRegion();

        var response = await PostWithVerificationAsync(
                "/user/auth/v2/token_by_phone_code",
                proof => new PhoneCodeLoginRequest { Phone = phone, Code = code, Captcha = proof },
                AccountJsonContext.Default.PhoneCodeLoginRequest,
                AccountJsonContext.Default.AccountLoginResponse,
                verify,
                cancellationToken)
            .ConfigureAwait(false);

        return await ReadUserAsync(response, phone, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UserInfo> SignInWithProviderAsync(ThirdPartyProvider provider, Func<Uri, bool> openBrowser,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openBrowser);
        if (_context.Region != LauncherRegion.Global)
            throw new NotSupportedException("Third-party sign-in is available for GRYPHLINE accounts.");

        var (route, host) = provider switch
        {
            ThirdPartyProvider.Google => ("google_login", "accounts.google.com"),
            ThirdPartyProvider.Apple => ("apple_login", "appleid.apple.com"),
            ThirdPartyProvider.Facebook => ("facebook_login", "www.facebook.com"),
            _ => throw new ArgumentOutOfRangeException(nameof(provider)),
        };
        var auth = await GetAsync("/third_party/v1/" + route + "?type=2",
            AccountJsonContext.Default.ThirdPartyAuthorizationResponse, cancellationToken).ConfigureAwait(false);
        ThrowIfRejected(auth);
        cancellationToken.ThrowIfCancellationRequested();
        if (auth.Data is not { Code: { Length: > 0 and <= 1024 } code } data ||
            !Uri.TryCreate(data.AuthUrl, UriKind.Absolute, out var browserUri) ||
            browserUri.Scheme != Uri.UriSchemeHttps || !browserUri.IsDefaultPort ||
            browserUri.UserInfo.Length != 0 || browserUri.IdnHost != host || !openBrowser(browserUri))
            throw new AccountAuthenticationException("login.mgr.failed_obtain_third_party_auth_url");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var pollPath = "/third_party/v1/channel_token_by_code?type=2&code=" + Uri.EscapeDataString(code);
        try
        {
            while (true)
            {
                var result = await GetAsync(pollPath, AccountJsonContext.Default.ThirdPartyChannelResponse, timeout.Token)
                    .ConfigureAwait(false);
                if (result.Status != 100)
                {
                    ThrowIfRejected(result);
                    if (result.Data is not { ChannelId: > 0, ChannelToken.Length: > 0 } exchange)
                        throw new AccountAuthenticationException("login.mgr.failed_obtain_third_party_channel_token");

                    var login = await PostAsync("/user/auth/v1/token_by_third_party_token", exchange,
                        AccountJsonContext.Default.ThirdPartyExchangeRequest, AccountJsonContext.Default.AccountLoginResponse,
                        timeout.Token).ConfigureAwait(false);
                    return await ReadUserAsync(login, null, timeout.Token).ConfigureAwait(false);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new AccountAuthenticationException("login.email.third_party_login_timeout_try_again");
        }
    }

    public async Task<ScanLoginTicket> CreateScanLoginAsync(CancellationToken cancellationToken)
    {
        EnsureChinaRegion();
        var response = await PostAsync(
                "/general/v1/gen_scan/login",
                new CreateScanLoginRequest(),
                AccountJsonContext.Default.CreateScanLoginRequest,
                AccountJsonContext.Default.ScanLoginResponse,
                cancellationToken)
            .ConfigureAwait(false);
        ThrowIfRejected(response);

        if (response.Data is not { ScanId: { Length: > 0 } scanId, ScanUrl: { Length: > 0 and <= 2048 } scanUrl }
            || !Uri.TryCreate(scanUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != "hypergryph")
        {
            throw new AccountAuthenticationException("账号服务未返回有效的登录二维码。");
        }

        var apps = response.Data.EnabledApps?
            .Select(app => app?.Name)
            .OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
        return new ScanLoginTicket(scanId, scanUrl, apps);
    }

    public async Task<ScanLoginResult> PollScanLoginAsync(ScanLoginTicket ticket, CancellationToken cancellationToken)
    {
        EnsureChinaRegion();
        ArgumentNullException.ThrowIfNull(ticket);
        var response = await GetAsync(
                "/general/v1/scan_status?scanId=" + Uri.EscapeDataString(ticket.ScanId),
                AccountJsonContext.Default.ScanLoginResponse,
                cancellationToken)
            .ConfigureAwait(false);
        switch (response.Status)
        {
            case 100: return ScanLoginProgress.Waiting;
            case 101: return ScanLoginProgress.AwaitingConfirmation;
            case 102: return ScanLoginProgress.Expired;
        }

        ThrowIfRejected(response);
        if (response is not { Status: 0, Data.ScanCode: { Length: > 0 } code })
            throw new AccountAuthenticationException("账号服务未返回扫码登录授权。");

        var login = await PostAsync(
                "/user/auth/v1/token_by_scan_code",
                new ScanCodeLoginRequest { ScanCode = code },
                AccountJsonContext.Default.ScanCodeLoginRequest,
                AccountJsonContext.Default.AccountLoginResponse,
                cancellationToken)
            .ConfigureAwait(false);
        return await ReadUserAsync(login, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> CreateBrowserSessionCodeAsync(string token, CancellationToken cancellationToken)
    {
        EnsureChinaRegion();
        var response = await PostAsync(
                "/user/info/v1/exchange_code_by_token",
                new BrowserSessionCodeRequest { Token = token },
                AccountJsonContext.Default.BrowserSessionCodeRequest,
                AccountJsonContext.Default.BrowserSessionCodeResponse,
                cancellationToken)
            .ConfigureAwait(false);
        ThrowIfRejected(response);
        return response.Status == 0 ? response.Data?.Code : null;
    }

    private async Task<TResponse> PostWithVerificationAsync<TRequest, TResponse>(
        string path,
        Func<AccountSecurityProof?, TRequest> createPayload,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        AccountSecurityVerifier? verify,
        CancellationToken cancellationToken)
        where TResponse : AccountResponse
    {
        var response = await PostAsync(path, createPayload(null), requestType, responseType, cancellationToken,
            returnChallenge: verify is not null).ConfigureAwait(false);
        if (verify is null || response.SecurityChallenge is not { Challenge: { Length: > 0 } challenge } data)
            return response;

        var riskType = _context.Region == LauncherRegion.Global ? data.RiskType : null;
        var siteKey = _context.Region == LauncherRegion.Global ? data.GeetestId : data.Gt;
        if (string.IsNullOrWhiteSpace(siteKey) ||
            _context.Region == LauncherRegion.Global && string.IsNullOrWhiteSpace(riskType))
            return response;
        var proof = await verify(new AccountSecurityChallenge(siteKey, challenge, data.Success != 1, data.NewCaptcha)
            { RiskType = riskType }, cancellationToken)
            .ConfigureAwait(false);
        if (proof is not { IsComplete: true })
            throw new OperationCanceledException(cancellationToken);

        if (riskType is not null ? proof.Geetest4?.Challenge != challenge : proof.Geetest4 is not null)
            ThrowIfRejected(response);
        return await PostAsync(path, createPayload(proof), requestType, responseType, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest payload,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken,
        bool returnChallenge = false)
        where TResponse : AccountResponse
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, requestType);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseAddress, path))
        {
            Content = new ByteArrayContent(bytes),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        SetHeaders(request);
        try
        {
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            return await ReadResponseAsync(response, responseType, cancellationToken, returnChallenge).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private Task<UserBasicResponse> GetBasicInfoAsync(
        string token,
        CancellationToken cancellationToken) =>
        GetAsync("/user/info/v1/basic?token=" + Uri.EscapeDataString(token),
            AccountJsonContext.Default.UserBasicResponse, cancellationToken);

    internal async Task AcceptUpdatedAgreementAsync(string token, CancellationToken cancellationToken)
    {
        EnsureChinaRegion();
        var result = await PostAsync("/user/info/v1/update_agreement", new AccountAgreementRequest(token),
            AccountJsonContext.Default.AccountAgreementRequest, AccountJsonContext.Default.AccountAgreementResponse,
            cancellationToken).ConfigureAwait(false);
        ThrowIfRejected(result);
        if (result.Status != 0 && result.StatusCode != 0)
            throw new AccountAuthenticationException("hyperlauncher.login.agreement_update_failed");
    }

    private async Task<TResponse> GetAsync<TResponse>(
        string path,
        JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken) where TResponse : AccountResponse
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, path))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        SetHeaders(request);

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadResponseAsync(response, responseType, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> IsSessionExpiredAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            var basic = await GetBasicInfoAsync(token, cancellationToken).ConfigureAwait(false);
            if (basic.Status == TokenExpiredStatus && !basic.HasSecurityVerification)
                return true;

            CheckBasicStatus(basic, token);
            return false;
        }
        catch (AccountAuthenticationException ex) when (ex.HttpStatus == HttpStatusCode.Unauthorized
                                                        && ex.Status == TokenExpiredStatus
                                                        && !ex.RequiresSecurityVerification)
        {
            return true;
        }
    }

    private async Task<UserInfo> ReadUserAsync(
        AccountLoginResponse response,
        string? phone,
        CancellationToken cancellationToken,
        string? email = null)
    {
        ThrowIfRejected(response);

        var data = response.EffectiveData;
        if (string.IsNullOrWhiteSpace(data.Token))
        {
            throw new AccountAuthenticationException("账号服务未返回登录令牌。");
        }

        var basic = await GetBasicInfoAsync(data.Token, cancellationToken).ConfigureAwait(false);
        CheckBasicStatus(basic, data.Token);

        var basicData = basic.Data;
        if (basicData is null || string.IsNullOrWhiteSpace(basicData.HgId))
        {
            throw new AccountAuthenticationException("登录后用户信息初始化失败，账号服务未返回用户 ID。");
        }

        return new UserInfo
        {
            UserId = basicData.HgId,
            Token = data.Token,
            Phone = basicData.Phone ?? phone,
            Email = basicData.Email ?? data.Email ?? email,
            DeviceToken = data.DeviceToken,
            IdentityNum = basicData.IdentityNum,
            IdentityName = basicData.IdentityName,
            NickName = basicData.NickName,
            IsMinor = basicData.IsMinor,
            IsLatestUserAgreement = basicData.IsLatestUserAgreement ?? data.IsLatestUserAgreement,
            PendingAgreementDocuments = basicData.IsLatestUserAgreement == false
                ? basicData.UpdatedAgreement?.OfType<string>().Distinct(StringComparer.Ordinal).ToArray() ?? [] : null,
            BanStartTs = basicData.BanStartTs,
            BanEndTs = basicData.BanEndTs,
            BanReason = basicData.BanReason,
        };
    }

    private static void CheckBasicStatus(UserBasicResponse response, string token)
    {
        if (!response.HasSecurityVerification && response.RestrictionKind is { } kind)
        {
            var data = response.Data;
            Uri? recoveryPage = null;
            if (kind == AccountRestrictionKind.DeactivationPending
                && Uri.TryCreate(data?.CancelDeactivationUrl, UriKind.Absolute, out var page)
                && page.Scheme == Uri.UriSchemeHttps && page.IdnHost == "user.hypergryph.com"
                && page.IsDefaultPort && page.UserInfo.Length == 0)
            {
                recoveryPage = page;
            }

            throw new AccountAuthenticationException("账号当前无法登录。", response.Status)
            {
                Restriction = new AccountRestriction
                {
                    Kind = kind,
                    StartTimestamp = kind == AccountRestrictionKind.Banned ? data?.BanStartTs : data?.DeletionRequestedAt,
                    EndTimestamp = kind == AccountRestrictionKind.Banned ? data?.BanEndTs : data?.DeletionScheduledAt,
                    Reason = kind == AccountRestrictionKind.Banned ? data?.BanReason : null,
                    RecoveryPage = recoveryPage,
                    RecoveryToken = recoveryPage is null ? null : token,
                },
            };
        }

        ThrowIfRejected(response);
    }

    private static void ThrowIfRejected(AccountResponse response)
    {
        var requiresVerification = response.HasSecurityVerification;
        var rejected = response.Status is { } status && status != 0
                       || response.StatusCode is { } statusCode && statusCode != 0
                       || response.CustomStatus is { } customStatus && customStatus != 0;
        if (!rejected && !requiresVerification) return;

        var message = requiresVerification
            ? "账号服务仍要求进行安全验证，请重新发起操作。"
            : string.IsNullOrWhiteSpace(response.ErrorMessage)
                ? "账号验证失败，请稍后重试。"
                : response.ErrorMessage;

        throw new AccountAuthenticationException(
            message,
            response.Status,
            response.CustomStatus,
            requiresVerification,
            statusCode: response.StatusCode);
    }

    private void EnsureChinaRegion()
    {
        if (_context.Region != LauncherRegion.China)
        {
            throw new AccountAuthenticationException("该操作仅适用于 Hypergryph 账号。");
        }
    }

    private void SetHeaders(HttpRequestMessage request)
    {
        request.Content?.Headers.ContentType = new MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8",
            };

        request.Headers.TryAddWithoutValidation("x-hg-launcher-device-id", _context.DeviceId);
        request.Headers.TryAddWithoutValidation("X-Language", _context.Region == LauncherRegion.Global ? "en-us" : "zh-cn");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new AccountAuthenticationException("无法连接账号服务，请检查网络后重试。", innerException: ex);
        }
    }

    private static async Task<TResponse> ReadResponseAsync<TResponse>(
        HttpResponseMessage response,
        JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken,
        bool returnChallenge = false)
        where TResponse : AccountResponse
    {
        TResponse? envelope;
        try
        {
            await using var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            envelope = await JsonSerializer
                .DeserializeAsync(stream, responseType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new AccountAuthenticationException("账号服务返回了无法识别的数据。", innerException: ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            if (returnChallenge && envelope?.HasSecurityVerification == true)
                return envelope;

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                && envelope is UserBasicResponse { RestrictionKind: not null, HasSecurityVerification: false })
                return envelope;

            var message = string.IsNullOrWhiteSpace(envelope?.ErrorMessage)
                ? $"账号服务暂时不可用（HTTP {(int)response.StatusCode}）。"
                : envelope.ErrorMessage;
            throw new AccountAuthenticationException(
                message,
                envelope?.Status,
                envelope?.CustomStatus,
                envelope?.HasSecurityVerification == true,
                statusCode: envelope?.StatusCode)
            {
                HttpStatus = response.StatusCode,
            };
        }

        return envelope
               ?? throw new AccountAuthenticationException("账号服务未返回有效数据。");
    }
}

internal abstract record AccountResponse
{
    [JsonPropertyName("status")] public int? Status { get; init; }

    [JsonPropertyName("statusCode")] public int? StatusCode { get; init; }

    [JsonPropertyName("customStatus")] public int? CustomStatus { get; init; }

    [JsonPropertyName("msg")] public string? Message { get; init; }

    [JsonPropertyName("message")] public string? AlternateMessage { get; init; }

    [JsonPropertyName("captcha")] public CaptchaData? Captcha { get; init; }

    [JsonIgnore]
    public string? ErrorMessage => string.IsNullOrWhiteSpace(Message) ? AlternateMessage : Message;

    [JsonIgnore] public virtual CaptchaData? SecurityChallenge => Captcha is { HasChallenge: true } ? Captcha : null;

    [JsonIgnore] public bool HasSecurityVerification => SecurityChallenge is not null;
}

internal sealed record PhoneCodeResponse : AccountResponse
{
    [JsonPropertyName("data")] public PhoneCodeData? Data { get; init; }

    [JsonIgnore]
    public override CaptchaData? SecurityChallenge =>
        Data?.Captcha is { HasChallenge: true } nested ? nested : base.SecurityChallenge;
}

internal sealed record ThirdPartyAuthorizationResponse : AccountResponse
{
    [JsonPropertyName("data")] public ThirdPartyAuthorizationData? Data { get; init; }
}

internal sealed record ThirdPartyAuthorizationData(
    [property: JsonPropertyName("authURL")] string? AuthUrl,
    [property: JsonPropertyName("code")] string? Code);

internal sealed record ThirdPartyChannelResponse : AccountResponse
{
    [JsonPropertyName("data")] public ThirdPartyExchangeRequest? Data { get; init; }
}

internal sealed record ThirdPartyExchangeRequest(
    [property: JsonPropertyName("channelId")] int ChannelId,
    [property: JsonPropertyName("channelToken")] string? ChannelToken);

internal sealed record AccountLoginResponse : AccountResponse
{
    [JsonPropertyName("data")] public LoginTokenData? Data { get; init; }

    [JsonPropertyName("token")] public string? Token { get; init; }

    [JsonPropertyName("hgId")] public string? HgId { get; init; }

    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("deviceToken")] public string? DeviceToken { get; init; }

    [JsonPropertyName("isLatestUserAgreement")] public bool IsLatestUserAgreement { get; init; }

    public LoginTokenData EffectiveData => Data is not null
        ? Data with
        {
            Token = Data.Token ?? Token,
            HgId = Data.HgId ?? HgId,
            Email = Data.Email ?? Email,
            DeviceToken = Data.DeviceToken ?? DeviceToken,
            IsLatestUserAgreement = Data.IsLatestUserAgreement || IsLatestUserAgreement,
            Captcha = Data.Captcha ?? Captcha,
        }
        : new LoginTokenData
        {
            Token = Token,
            HgId = HgId,
            Email = Email,
            DeviceToken = DeviceToken,
            IsLatestUserAgreement = IsLatestUserAgreement,
            Captcha = Captcha,
        };

    [JsonIgnore]
    public override CaptchaData? SecurityChallenge =>
        Data?.Captcha is { HasChallenge: true } nested ? nested : base.SecurityChallenge;
}

internal sealed record UserBasicResponse : AccountResponse
{
    [JsonPropertyName("data")] public UserBasicData? Data { get; init; }

    [JsonIgnore]
    public AccountRestrictionKind? RestrictionKind => Status switch
    {
        8 => AccountRestrictionKind.DeletionPending,
        9 => AccountRestrictionKind.DeactivationPending,
        10 => AccountRestrictionKind.Banned,
        _ => null,
    };
}

internal sealed record ScanLoginResponse : AccountResponse
{
    [JsonPropertyName("data")] public ScanLoginData? Data { get; init; }
}

internal sealed record ScanLoginData
{
    [JsonPropertyName("scanId")] public string? ScanId { get; init; }
    [JsonPropertyName("scanUrl")] public string? ScanUrl { get; init; }
    [JsonPropertyName("scanCode")] public string? ScanCode { get; init; }
    [JsonPropertyName("enableScanAppList")] public ScanLoginApp?[]? EnabledApps { get; init; }
}

internal sealed record ScanLoginApp
{
    [JsonPropertyName("name")] public string? Name { get; init; }
}

internal sealed record BrowserSessionCodeResponse : AccountResponse
{
    [JsonPropertyName("data")] public BrowserSessionCodeData? Data { get; init; }
}

internal sealed record BrowserSessionCodeData
{
    [JsonPropertyName("code")] public string? Code { get; init; }
}

internal sealed record UserBasicData
{
    [JsonPropertyName("hgId")] public string? HgId { get; init; }

    [JsonPropertyName("phone")] public string? Phone { get; init; }

    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("identityNum")] public string? IdentityNum { get; init; }

    [JsonPropertyName("identityName")] public string? IdentityName { get; init; }

    [JsonPropertyName("nickName")] public string? NickName { get; init; }

    [JsonPropertyName("isMinor")] public bool? IsMinor { get; init; }

    [JsonPropertyName("isLatestUserAgreement")] public bool? IsLatestUserAgreement { get; init; }
    [JsonPropertyName("updatedAgreement")] public string?[]? UpdatedAgreement { get; init; }

    [JsonPropertyName("banStartTs")] public long? BanStartTs { get; init; }

    [JsonPropertyName("banEndTs")] public long? BanEndTs { get; init; }

    [JsonPropertyName("banReason")] public string? BanReason { get; init; }

    [JsonPropertyName("deleteRequestTs")] public long? DeleteRequestTs { get; init; }
    [JsonPropertyName("delete_request_ts")] public long? LegacyDeleteRequestTs { get; init; }
    [JsonPropertyName("deleteCommitTs")] public long? DeleteCommitTs { get; init; }
    [JsonPropertyName("delete_commit_ts")] public long? LegacyDeleteCommitTs { get; init; }
    [JsonPropertyName("cancel_deactivate_url")] public string? CancelDeactivationUrl { get; init; }

    [JsonIgnore] public long? DeletionRequestedAt => DeleteRequestTs ?? LegacyDeleteRequestTs;
    [JsonIgnore] public long? DeletionScheduledAt => DeleteCommitTs ?? LegacyDeleteCommitTs;
}

internal sealed record PhoneCodeData
{
    [JsonPropertyName("captcha")] public CaptchaData? Captcha { get; init; }
}

internal sealed record LoginTokenData
{
    [JsonPropertyName("token")] public string? Token { get; init; }

    [JsonPropertyName("hgId")] public string? HgId { get; init; }

    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("deviceToken")] public string? DeviceToken { get; init; }

    [JsonPropertyName("isLatestUserAgreement")] public bool IsLatestUserAgreement { get; init; }

    [JsonPropertyName("captcha")] public CaptchaData? Captcha { get; init; }
}

internal sealed record CaptchaData
{
    [JsonPropertyName("success")] public int? Success { get; init; }

    [JsonPropertyName("gt")] public string? Gt { get; init; }

    [JsonPropertyName("geetestId")] public string? GeetestId { get; init; }

    [JsonPropertyName("challenge")] public string? Challenge { get; init; }

    [JsonPropertyName("riskType")] public string? RiskType { get; init; }

    [JsonPropertyName("new_captcha")] public bool NewCaptcha { get; init; }

    [JsonIgnore]
    public bool HasChallenge =>
        NewCaptcha
        || !string.IsNullOrWhiteSpace(Gt)
        || !string.IsNullOrWhiteSpace(GeetestId)
        || !string.IsNullOrWhiteSpace(Challenge)
        || !string.IsNullOrWhiteSpace(RiskType);
}

internal abstract record VerifiedAccountRequest
{
    [JsonPropertyName("captcha")] public AccountSecurityProof? Captcha { get; init; }
}

internal sealed record SendPhoneCodeRequest : VerifiedAccountRequest
{
    [JsonPropertyName("phone")] public required string Phone { get; init; }

    [JsonPropertyName("type")] public int Type { get; init; } = 2;
}

internal sealed record PasswordLoginRequest : VerifiedAccountRequest
{
    [JsonPropertyName("phone")] public required string Phone { get; init; }

    [JsonPropertyName("password")] public required string Password { get; init; }
}

internal sealed record EmailLoginRequest
{
    [JsonPropertyName("email")] public required string Email { get; init; }
    [JsonPropertyName("password")] public required string Password { get; init; }
    [JsonPropertyName("from")] public int From { get; init; }
    [JsonPropertyName("captcha")] public AccountSecurityProofV4? Captcha { get; init; }
}

internal sealed record PhoneCodeLoginRequest : VerifiedAccountRequest
{
    [JsonPropertyName("phone")] public required string Phone { get; init; }

    [JsonPropertyName("code")] public required string Code { get; init; }
}

internal sealed record CreateScanLoginRequest
{
    [JsonPropertyName("code")] public string Code { get; init; } = "";
}

internal sealed record ScanCodeLoginRequest
{
    [JsonPropertyName("scanCode")] public required string ScanCode { get; init; }
    [JsonPropertyName("from")] public int From { get; init; }
}

internal sealed record BrowserSessionCodeRequest
{
    [JsonPropertyName("token")] public required string Token { get; init; }
    [JsonPropertyName("source")] public string Source { get; init; } = "launcher";
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SendPhoneCodeRequest))]
[JsonSerializable(typeof(PasswordLoginRequest))]
[JsonSerializable(typeof(EmailLoginRequest))]
[JsonSerializable(typeof(PhoneCodeLoginRequest))]
[JsonSerializable(typeof(CreateScanLoginRequest))]
[JsonSerializable(typeof(ScanCodeLoginRequest))]
[JsonSerializable(typeof(BrowserSessionCodeRequest))]
[JsonSerializable(typeof(PhoneCodeResponse))]
[JsonSerializable(typeof(AccountLoginResponse))]
[JsonSerializable(typeof(UserBasicResponse))]
[JsonSerializable(typeof(ScanLoginResponse))]
[JsonSerializable(typeof(BrowserSessionCodeResponse))]
[JsonSerializable(typeof(ThirdPartyAuthorizationResponse))]
[JsonSerializable(typeof(ThirdPartyChannelResponse))]
[JsonSerializable(typeof(ThirdPartyExchangeRequest))]
[JsonSerializable(typeof(AccountAgreementRequest))]
[JsonSerializable(typeof(AccountAgreementResponse))]
internal sealed partial class AccountJsonContext : JsonSerializerContext;

internal sealed record AccountAgreementRequest([property: JsonPropertyName("token")] string Token);
internal sealed record AccountAgreementResponse : AccountResponse;
