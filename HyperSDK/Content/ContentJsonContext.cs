using System.Text.Json;              
using System.Text.Json.Serialization;

namespace HyperSDK.Content;

internal sealed record CacheFile
{

    [JsonPropertyName("key")] public string? Key { get; init; }

    [JsonPropertyName("stored_at")] public long StoredAtUnixMilliseconds { get; init; }

    [JsonPropertyName("expires_at")] public long ExpiresAtUnixMilliseconds { get; init; }

    [JsonPropertyName("payload")] public string? Payload { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(CacheFile))]
internal sealed partial class ContentJsonContext : JsonSerializerContext;
