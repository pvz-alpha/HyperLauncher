using System.Text.Json;              
using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Content;

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = false)]
[JsonSerializable(typeof(NativeProxyEnvelope))]
[JsonSerializable(typeof(NativeProxyResponseEnvelope))]
[JsonSerializable(typeof(ManifestEntry))]
[JsonSerializable(typeof(VideoDegradationPolicyDto))]
[JsonSerializable(typeof(VideoDegradationRuleConfig))]
internal sealed partial class GameContentJsonContext : JsonSerializerContext;
