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

        var requiresVerification = response.Data?.Captcha?.HasChallenge == true;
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

        return ReadUser(response, phone);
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

        return ReadUser(response, phone);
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
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8",
        };
        request.Headers.TryAddWithoutValidation("x-hg-launcher-device-id", _context.DeviceId);
        request.Headers.TryAddWithoutValidation("X-Language", "zh-cn");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(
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
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        using (response)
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
                var message = string.IsNullOrWhiteSpace(envelope?.Message)
                    ? $"账号服务暂时不可用（HTTP {(int)response.StatusCode}）。"
                    : envelope.Message;
                throw new AccountAuthenticationException(
                    message,
                    envelope?.Status,
                    envelope?.CustomStatus,
                    envelope?.HasSecurityVerification == true);
            }

            return envelope
                   ?? throw new AccountAuthenticationException("账号服务未返回有效数据。");
        }
    }

    private static UserInfo ReadUser(AccountLoginResponse response, string phone)
    {
        ThrowIfRejected(response, response.Data?.Captcha);

        var data = response.Data;
        if (data is null || string.IsNullOrWhiteSpace(data.Token) || string.IsNullOrWhiteSpace(data.HgId))
        {
            throw new AccountAuthenticationException("账号服务未返回完整的登录凭据。");
        }

        return new UserInfo
        {
            UserId = data.HgId,
            Token = data.Token,
            Phone = phone,
            Email = data.Email,
            DeviceToken = data.DeviceToken,
            IsLatestUserAgreement = data.IsLatestUserAgreement,
        };
    }

    private static void ThrowIfRejected(AccountResponse response, CaptchaData? captcha)
    {
        var requiresVerification = captcha?.HasChallenge == true;
        if (response.Status == 0 && !requiresVerification) return;

        var message = requiresVerification
            ? "账号服务要求先完成安全验证，当前版本暂不支持该验证流程。"
            : string.IsNullOrWhiteSpace(response.Message)
                ? "账号验证失败，请稍后重试。"
                : response.Message;

        throw new AccountAuthenticationException(
            message,
            response.Status,
            response.CustomStatus,
            requiresVerification);
    }

    private void EnsureChinaRegion()
    {
        if (_context.Region != LauncherRegion.China)
        {
            throw new AccountAuthenticationException("当前版本暂不支持国际服账号登录。");
        }
    }
}

internal abstract record AccountResponse
{
    [JsonPropertyName("status")] public int? Status { get; init; }

    [JsonPropertyName("customStatus")] public int? CustomStatus { get; init; }

    [JsonPropertyName("msg")] public string? Message { get; init; }

    [JsonIgnore] public abstract bool HasSecurityVerification { get; }
}

internal sealed record PhoneCodeResponse : AccountResponse
{
    [JsonPropertyName("data")] public PhoneCodeData? Data { get; init; }

    public override bool HasSecurityVerification => Data?.Captcha?.HasChallenge == true;
}

internal sealed record AccountLoginResponse : AccountResponse
{
    [JsonPropertyName("data")] public LoginTokenData? Data { get; init; }

    public override bool HasSecurityVerification => Data?.Captcha?.HasChallenge == true;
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
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SendPhoneCodeRequest))]
[JsonSerializable(typeof(PasswordLoginRequest))]
[JsonSerializable(typeof(PhoneCodeLoginRequest))]
[JsonSerializable(typeof(PhoneCodeResponse))]
[JsonSerializable(typeof(AccountLoginResponse))]
internal sealed partial class AccountJsonContext : JsonSerializerContext;
