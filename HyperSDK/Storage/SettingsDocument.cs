using System.Text.Json.Serialization;
using HyperSDK.Abstractions;

namespace HyperSDK.Storage;

internal sealed record SettingsDocument
{

    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    [JsonPropertyName("launcher")]
    public LauncherSettings Launcher { get; init; } = new();

    [JsonPropertyName("games")]
    public Dictionary<string, GameSettings> Games { get; init; } = [];
}
