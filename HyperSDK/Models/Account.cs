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

public sealed record MicrocodeInfo
{
    public string? CpuName { get; init; }

    public string? BaseboardName { get; init; }

    [JsonPropertyName("microcode_ver")] public string? MicrocodeVersion { get; init; }

    public string? BiosReleaseDate { get; init; }

    public bool FirstCheck { get; init; }
}

public sealed record ManifestEntry
{

    [JsonPropertyName("path")] public string Path { get; init; } = "";

    [JsonPropertyName("md5")] public string? Md5 { get; init; }

    [JsonPropertyName("size")] public long Size { get; init; }
}

public sealed record VerifyManifest
{
    [JsonPropertyName("move")] public IReadOnlyList<ManifestEntry>? Move { get; init; }
    [JsonPropertyName("patch")] public IReadOnlyList<ManifestEntry>? Patch { get; init; }
}
