using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record UserInfo
{
    [JsonPropertyName("user_id")] public string UserId { get; init; } = "";

    [JsonPropertyName("token")] public string? Token { get; init; }

    [JsonPropertyName("nick_name")] public string? NickName { get; init; }
    [JsonPropertyName("phone")] public string? Phone { get; init; }
    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("device_token")] public string? DeviceToken { get; init; }

    [JsonPropertyName("is_latest_user_agreement")] public bool IsLatestUserAgreement { get; init; }

    [JsonIgnore] public bool IsSignedIn => !string.IsNullOrEmpty(UserId);
}

public sealed record MicrocodeInfo
{
    [JsonPropertyName("cpu_name")] public string? CpuName { get; init; }

    [JsonPropertyName("baseboard_name")] public string? BaseboardName { get; init; }

    [JsonPropertyName("microcode_ver")] public string? MicrocodeVersion { get; init; }

    [JsonPropertyName("bios_release_date")] public string? BiosReleaseDate { get; init; }

    [JsonPropertyName("first_check")] public bool FirstCheck { get; init; }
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
