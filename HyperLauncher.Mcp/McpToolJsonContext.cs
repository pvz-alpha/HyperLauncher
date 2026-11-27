using System.Text.Json.Serialization;

namespace HyperLauncher.Mcp;

// 所有 MCP 工具输出均通过源生成上下文以 snake_case 序列化，避免触发反射与裁剪警告。
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpOperationResult))]
[JsonSerializable(typeof(McpGameState))]
[JsonSerializable(typeof(McpGame[]))]
[JsonSerializable(typeof(McpGame))]
[JsonSerializable(typeof(McpInstallation))]
[JsonSerializable(typeof(McpProgress))]
public partial class McpToolJsonContext : JsonSerializerContext;

// MCP 协议要求 structuredContent 为 JSON 对象，列表响应使用内部包装类型保持外部公开契约精简。
internal sealed record McpGameListPayload(McpGame[] Games);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpGameListPayload))]
internal partial class GameMcpInternalJsonContext : JsonSerializerContext;
