using System.Text.Json.Serialization;

namespace HyperSDK.Models;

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
