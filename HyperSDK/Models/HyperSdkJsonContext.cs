using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperSDK.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(Game))]
[JsonSerializable(typeof(IReadOnlyList<Game>))]
[JsonSerializable(typeof(DownloadState))]
[JsonSerializable(typeof(DownloadProgress))]
[JsonSerializable(typeof(MainButtonPresentation))]
[JsonSerializable(typeof(PreDownloadPresentation))]
[JsonSerializable(typeof(UserInfo))]
[JsonSerializable(typeof(MicrocodeInfo))]
[JsonSerializable(typeof(ManifestEntry))]
[JsonSerializable(typeof(VerifyManifest))]
public sealed partial class HyperSdkJsonContext : JsonSerializerContext;
