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
    public string? RiskType { get; init; }
    public bool UsesGeetest4 => RiskType is not null;
}

public sealed class AccountSecurityProof(string challenge, string validate, string seccode)
{
    [JsonPropertyName("geetest_challenge")] public string Challenge { get; } = challenge;
    [JsonPropertyName("geetest_validate")] public string Validate { get; } = validate;
    [JsonPropertyName("geetest_seccode")] public string Seccode { get; } = seccode;
    [JsonIgnore] public AccountSecurityProofV4? Geetest4 { get; init; }

    [JsonIgnore] public bool IsComplete =>
        Geetest4?.IsComplete ?? (!string.IsNullOrWhiteSpace(Challenge)
        && !string.IsNullOrWhiteSpace(Validate)
        && !string.IsNullOrWhiteSpace(Seccode));
}

public sealed class AccountSecurityProofV4(string challenge, string lotNumber, string passToken, string generatedAt, string output)
{
    [JsonPropertyName("challenge")] public string Challenge { get; } = challenge;
    [JsonPropertyName("lot_number")] public string LotNumber { get; } = lotNumber;
    [JsonPropertyName("pass_token")] public string PassToken { get; } = passToken;
    [JsonPropertyName("gen_time")] public string GeneratedAt { get; } = generatedAt;
    [JsonPropertyName("captcha_output")] public string Output { get; } = output;
    [JsonIgnore] public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Challenge) && !string.IsNullOrWhiteSpace(LotNumber) &&
        !string.IsNullOrWhiteSpace(PassToken) && !string.IsNullOrWhiteSpace(GeneratedAt) && !string.IsNullOrWhiteSpace(Output);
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

public readonly union ScanLoginResult(ScanLoginProgress, UserInfo);

public enum AccountRestrictionKind
{
    DeletionPending,
    DeactivationPending,
    Banned,
}

public sealed class AccountRestriction
{
    public required AccountRestrictionKind Kind { get; init; }
    public long? StartTimestamp { get; init; }
    public long? EndTimestamp { get; init; }
    public string? Reason { get; init; }
    public bool CanRecover => RecoveryPage is not null;

    internal Uri? RecoveryPage { get; init; }
    internal string? RecoveryToken { get; init; }
}

public sealed class AccountAuthenticationException(
    string message,
    int? status = null,
    int? customStatus = null,
    bool requiresSecurityVerification = false,
    Exception? innerException = null,
    int? statusCode = null) : Exception(message, innerException)
{
    public int? Status { get; } = status;

    public int? CustomStatus { get; } = customStatus;

    public int? StatusCode { get; } = statusCode;

    public bool RequiresSecurityVerification { get; } = requiresSecurityVerification;

    public AccountRestriction? Restriction { get; internal init; }

    internal HttpStatusCode? HttpStatus { get; init; }
}
