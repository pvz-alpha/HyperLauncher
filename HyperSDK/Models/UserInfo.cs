using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record UserInfo
{
    public string UserId { get; init; } = "";

    public string? Token { get; init; }

    public string? NickName { get; init; }
    public string? Phone { get; init; }
    public string? Email { get; init; }
    public string? IdentityNum { get; init; }
    public string? IdentityName { get; init; }

    public string? DeviceToken { get; init; }

    public bool? IsMinor { get; init; }

    public bool IsLatestUserAgreement { get; init; }
    internal IReadOnlyList<string>? PendingAgreementDocuments { get; init; }

    public long? BanStartTs { get; init; }

    public long? BanEndTs { get; init; }

    public string? BanReason { get; init; }

    [JsonIgnore] public bool IsSignedIn => !string.IsNullOrEmpty(UserId);
}
