using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperSDK.Api;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(BatchProxyRequest))]
[JsonSerializable(typeof(BatchProxyResponse))]
[JsonSerializable(typeof(ApiErrorEnvelope))]
[JsonSerializable(typeof(GetKanbanResponse))]
[JsonSerializable(typeof(GetGameAccountListResponse))]
[JsonSerializable(typeof(GamePurchaseStatus))]
[JsonSerializable(typeof(GetSurveyPotResponse))]
public sealed partial class ApiJsonContext : JsonSerializerContext;
