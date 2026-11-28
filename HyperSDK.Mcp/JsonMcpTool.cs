using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

public delegate ValueTask<CallToolResult> McpToolDispatch(
    Func<ValueTask<CallToolResult>> invoke, CancellationToken cancellationToken);

// 显式工具封装，绕过反射式 WithTools 扫描并供 GUI 工具复用统一的结构化结果构造。
public sealed class JsonMcpTool : McpServerTool
{
    public static JsonElement EmptyInput { get; } = ParseSchema("""{"type":"object","additionalProperties":false}""");

    private readonly Func<IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<CallToolResult>> _invoke;
    private readonly McpToolDispatch? _dispatch;

    public JsonMcpTool(
        Tool tool,
        Func<IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<CallToolResult>> invoke,
        McpToolDispatch? dispatch = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool.Name, nameof(tool));
        ArgumentNullException.ThrowIfNull(invoke);

        ProtocolTool = tool;
        _invoke = invoke;
        _dispatch = dispatch;
    }

    public override Tool ProtocolTool { get; }

    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var arguments = AsReadOnlyArguments(request.Params?.Arguments);
            if (_dispatch is null)
                return await _invoke(arguments, cancellationToken).ConfigureAwait(false);

            return await _dispatch(() => _invoke(arguments, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Trace.TraceError("MCP 工具 {0} 执行失败：{1}", ProtocolTool.Name, error.GetType().Name);
            return Error("operation_failed", "The launcher could not complete the operation.");
        }
    }

    public static CallToolResult Result(McpOperationResult value) =>
        Result(value, McpToolJsonContext.Default.McpOperationResult,
            value.Status is not ("ok" or "accepted" or "paused" or "started" or "submitted"));

    public static CallToolResult Error(string status, string message) =>
        Result(new McpOperationResult(status, message), McpToolJsonContext.Default.McpOperationResult, isError: true);

    public static JsonElement ParseSchema(string schema)
    {
        using var document = JsonDocument.Parse(schema);
        return document.RootElement.Clone();
    }

    public static CallToolResult Result<T>(T value, JsonTypeInfo<T> typeInfo, bool isError = false)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        var element = JsonSerializer.SerializeToElement(value, typeInfo);
        return new CallToolResult
        {
            IsError = isError,
            // 仅当顶层为 JSON 对象时写入 structuredContent，避免严格 MCP 客户端校验非对象载荷失败。
            StructuredContent = element.ValueKind == JsonValueKind.Object ? element : null,
            Content = [new TextContentBlock { Text = element.GetRawText() }],
        };
    }

    // 兼容协议层参数字典同时以 IDictionary 或 IReadOnlyDictionary 暴露的情况，常规字典直接零拷贝复用。
    private static IReadOnlyDictionary<string, JsonElement>? AsReadOnlyArguments(
        IEnumerable<KeyValuePair<string, JsonElement>>? arguments) =>
        arguments switch
        {
            null => null,
            IReadOnlyDictionary<string, JsonElement> readOnly => readOnly,
            _ => new Dictionary<string, JsonElement>(arguments),
        };
}
