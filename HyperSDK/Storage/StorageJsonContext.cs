using System.Text.Json;              
using System.Text.Json.Serialization; 
using HyperSDK.Abstractions;

namespace HyperSDK.Storage;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    WriteIndented = true)]
[JsonSerializable(typeof(SettingsDocument))]
[JsonSerializable(typeof(LauncherSettings))]
[JsonSerializable(typeof(GameSettings))]
[JsonSerializable(typeof(GameInjectionSettings))]
[JsonSerializable(typeof(InjectionMethod))]
[JsonSerializable(typeof(WindowPlacement))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;
