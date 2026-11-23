using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Install;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    WriteIndented = true)]
[JsonSerializable(typeof(VerifyManifest))]
[JsonSerializable(typeof(OfficialPatchManifest))]
internal sealed partial class InstallJsonContext : JsonSerializerContext;
