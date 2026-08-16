using System.Text.Json.Serialization;

namespace HyperSDK.Samples;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(SampleGameInfo))]
[JsonSerializable(typeof(SampleIpResponse))]
[JsonSerializable(typeof(SamplePackage))]
[JsonSerializable(typeof(SampleFullPackage))]
[JsonSerializable(typeof(SampleDeltaPackage))]
[JsonSerializable(typeof(IReadOnlyList<SampleGameInfo>))]
public sealed partial class SampleJsonContext : JsonSerializerContext;
