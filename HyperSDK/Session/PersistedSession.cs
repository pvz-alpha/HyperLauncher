using System.Text.Json;              
using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Session;

internal sealed record PersistedSession
{
    internal const int CurrentVersion = 1;

    [JsonPropertyName("v")] public int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("user")] public UserInfo? User { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(PersistedSession))]
internal sealed partial class SessionJsonContext : JsonSerializerContext;
