using System.Net;
using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record PhoneCodeResult
{
    public bool Sent { get; init; }

    public bool RequiresSecurityVerification { get; init; }
}

public sealed class AccountSecurityChallenge(string siteKey, string challenge, bool offline, bool newCaptcha)
{
    public string SiteKey { get; } = siteKey;
    public string Challenge { get; } = challenge;
    public bool Offline { get; } = offline;
    public bool NewCaptcha { get; } = newCaptcha;
}

public sealed class AccountSecurityProof(string challenge, string validate, string seccode)
{
    [JsonPropertyName("geetest_challenge")] public string Challenge { get; } = challenge;
    [JsonPropertyName("geetest_validate")] public string Validate { get; } = validate;
    [JsonPropertyName("geetest_seccode")] public string Seccode { get; } = seccode;

    [JsonIgnore] public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Challenge)
        && !string.IsNullOrWhiteSpace(Validate)
        && !string.IsNullOrWhiteSpace(Seccode);
}

public delegate Task<AccountSecurityProof?> AccountSecurityVerifier(
    AccountSecurityChallenge challenge,
    CancellationToken cancellationToken);

public sealed class ScanLoginTicket
{
    internal ScanLoginTicket(string scanId, string scanUrl, IReadOnlyList<string>? supportedApps = null) =>
        (ScanId, ScanUrl, SupportedApps) = (scanId, scanUrl, supportedApps ?? []);

    internal string ScanId { get; }
    public string ScanUrl { get; }
    public IReadOnlyList<string> SupportedApps { get; }
}

public enum ScanLoginProgress
{
    Waiting,
    AwaitingConfirmation,
    Expired,
}

public union ScanLoginResult(ScanLoginProgress, UserInfo);

public sealed class AccountAuthenticationException : Exception
{
    public AccountAuthenticationException(
        string message,
        int? status = null,
        int? customStatus = null,
        bool requiresSecurityVerification = false,
        Exception? innerException = null,
        int? statusCode = null)
        : base(message, innerException)
    {
        Status = status;
        CustomStatus = customStatus;
        RequiresSecurityVerification = requiresSecurityVerification;
        StatusCode = statusCode;
    }

    public int? Status { get; }

    public int? CustomStatus { get; }

    public int? StatusCode { get; }

    public bool RequiresSecurityVerification { get; }

    internal HttpStatusCode? HttpStatus { get; init; }
}
