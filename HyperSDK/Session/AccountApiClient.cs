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

    private readonly HttpClient _http;
    private readonly BootstrapContext _context;

    public AccountApiClient(HttpClient http, BootstrapContext context)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(context);

        _http = http;
        _context = context;
    }

    public async Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        CancellationToken cancellationToken)
    {
        EnsureChinaRegion();

        var response = await PostAsync(
                "/general/v1/send_phone_code",
                new SendPhoneCodeRequest { Phone = phone },
                AccountJsonContext.Default.SendPhoneCodeRequest,
                AccountJsonContext.Default.PhoneCodeResponse,
                cancellationToken)
            .ConfigureAwait(false);

        var requiresVerification = response.HasSecurityVerification;
        if (response.Status != 0 && !requiresVerification)
        {
            ThrowIfRejected(response, response.Data?.Captcha);
        }

        return new PhoneCodeResult
        {
            Sent = !requiresVerification,
            RequiresSecurityVerification = requiresVerification,
        };
    }

    public async Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        CancellationToken cancellationToken)
    {
        EnsureChinaRegion();

        var response = await PostAsync(
                "/user/auth/v1/token_by_phone_password",
                new PasswordLoginRequest { Phone = phone, Password = password },
                AccountJsonContext.Default.PasswordLoginRequest,
                AccountJsonContext.Default.AccountLoginResponse,
                cancellationToken)
            .ConfigureAwait(false);

        return await ReadUserAsync(response, phone, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        CancellationToken cancellationToken)
    {
        EnsureChinaRegion();

        var response = await PostAsync(
                "/user/auth/v2/token_by_phone_code",
                new PhoneCodeLoginRequest { Phone = phone, Code = code },
                AccountJsonContext.Default.PhoneCodeLoginRequest,
                AccountJsonContext.Default.AccountLoginResponse,
                cancellationToken)
            .ConfigureAwait(false);

        return await ReadUserAsync(response, phone, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest payload,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken)
        where TResponse : AccountResponse
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, requestType);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ChinaBaseAddress, path))
        {
            Content = new ByteArrayContent(bytes),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        SetHeaders(request);
        try
        {
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            return await ReadResponseAsync(response, responseType, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<UserBasicResponse> GetBasicInfoAsync(
        string token,
        CancellationToken cancellationToken)
    {
        var path = "/user/info/v1/basic?token=" + Uri.EscapeDataString(token);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ChinaBaseAddress, path))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        SetHeaders(request);

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadResponseAsync(
                response,
                AccountJsonContext.Default.UserBasicResponse,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<bool> IsSessionExpiredAsync(string token, CancellationToken cancellationToken)
    {
        EnsureChinaRegion();

        try
        {
            var basic = await GetBasicInfoAsync(token, cancellationToken).ConfigureAwait(false);
            if (basic.Status == TokenExpiredStatus && !basic.HasSecurityVerification)
                return true;

            ThrowIfRejected(basic, basic.Captcha);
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
        string phone,
        CancellationToken cancellationToken)
    {
        ThrowIfRejected(response, response.Data?.Captcha);

        var data = response.EffectiveData;
        if (string.IsNullOrWhiteSpace(data.Token))
        {
            throw new AccountAuthenticationException("账号服务未返回登录令牌。");
        }

        var basic = await GetBasicInfoAsync(data.Token, cancellationToken).ConfigureAwait(false);
        ThrowIfRejected(basic, basic.Captcha);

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
            Email = basicData.Email ?? data.Email,
            DeviceToken = data.DeviceToken,
            IdentityNum = basicData.IdentityNum,
            IdentityName = basicData.IdentityName,
            NickName = basicData.NickName,
            IsMinor = basicData.IsMinor,
            IsLatestUserAgreement = basicData.IsLatestUserAgreement ?? data.IsLatestUserAgreement,
            BanStartTs = basicData.BanStartTs,
            BanEndTs = basicData.BanEndTs,
            BanReason = basicData.BanReason,
        };
    }

    private static void ThrowIfRejected(AccountResponse response, CaptchaData? captcha)
    {
        var requiresVerification = captcha?.HasChallenge == true || response.Captcha?.HasChallenge == true;
        var rejected = response.Status is { } status && status != 0
                       || response.StatusCode is { } statusCode && statusCode != 0
                       || response.CustomStatus is { } customStatus && customStatus != 0;
        if (!rejected && !requiresVerification) return;

        var message = requiresVerification
            ? "账号服务要求先完成安全验证，当前版本暂不支持该验证流程。"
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
            throw new AccountAuthenticationException("当前版本暂不支持国际服账号登录。");
        }
    }

    private void SetHeaders(HttpRequestMessage request)
    {
        if (request.Content is not null)
        {
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8",
            };
        }

        request.Headers.TryAddWithoutValidation("x-hg-launcher-device-id", _context.DeviceId);
        request.Headers.TryAddWithoutValidation("X-Language", "zh-cn");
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
        CancellationToken cancellationToken)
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

    [JsonIgnore] public abstract bool HasSecurityVerification { get; }
}

internal sealed record PhoneCodeResponse : AccountResponse
{
    [JsonPropertyName("data")] public PhoneCodeData? Data { get; init; }

    public override bool HasSecurityVerification => Data?.Captcha?.HasChallenge == true || Captcha?.HasChallenge == true;
}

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

    public override bool HasSecurityVerification => EffectiveData.Captcha?.HasChallenge == true;
}

internal sealed record UserBasicResponse : AccountResponse
{
    [JsonPropertyName("data")] public UserBasicData? Data { get; init; }

    public override bool HasSecurityVerification => Captcha?.HasChallenge == true;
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

    [JsonPropertyName("banStartTs")] public long? BanStartTs { get; init; }

    [JsonPropertyName("banEndTs")] public long? BanEndTs { get; init; }

    [JsonPropertyName("banReason")] public string? BanReason { get; init; }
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

internal sealed record SendPhoneCodeRequest
{
    [JsonPropertyName("phone")] public required string Phone { get; init; }

    [JsonPropertyName("type")] public int Type { get; init; } = 2;
}

internal sealed record PasswordLoginRequest
{
    [JsonPropertyName("phone")] public required string Phone { get; init; }

    [JsonPropertyName("password")] public required string Password { get; init; }
}

internal sealed record PhoneCodeLoginRequest
{
    [JsonPropertyName("phone")] public required string Phone { get; init; }

    [JsonPropertyName("code")] public required string Code { get; init; }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SendPhoneCodeRequest))]
[JsonSerializable(typeof(PasswordLoginRequest))]
[JsonSerializable(typeof(PhoneCodeLoginRequest))]
[JsonSerializable(typeof(PhoneCodeResponse))]
[JsonSerializable(typeof(AccountLoginResponse))]
[JsonSerializable(typeof(UserBasicResponse))]
internal sealed partial class AccountJsonContext : JsonSerializerContext;
