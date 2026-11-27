using HyperSDK.Abstractions;

namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

public sealed record McpToolsDetail(IReadOnlyList<McpToolItem> Tools)
{
    internal const string TitleKey = "settings.mcp.tools_title";

    // 新注册的工具尚无界面文案时，仍可显示工具随协议提供的说明。
    internal McpToolsDetail Localize(ILocalizationService localization) => new(
    [
        .. Tools.Select(tool =>
        {
            var key = $"settings.mcp.tool.{tool.Name}";
            var description = localization[key];
            return description == key ? tool : tool with { Description = description };
        }),
    ]);
}

/// <summary>单条 MCP 工具展示项；无说明时由视图隐藏说明行，不保留空白占位。</summary>
public sealed record McpToolItem(string Name, string? Description)
{
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}
