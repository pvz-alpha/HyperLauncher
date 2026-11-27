using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Mcp;

/// <summary>提供与宿主无关的游戏公告查询及可选打开工具。</summary>
public static class AnnouncementMcpTools
{
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    private static readonly JsonElement OpenAnnouncementInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"id":{"type":"string","description":"ID returned by list_announcements.","pattern":"^[0-9a-f]{64}$"}},"required":["id"],"additionalProperties":false}
        """);

    private static readonly ToolAnnotations ListAnnotations = new()
    {
        ReadOnlyHint = true,
        OpenWorldHint = false,
    };

    private static readonly ToolAnnotations OpenAnnotations = new()
    {
        ReadOnlyHint = false,
        DestructiveHint = false,
        IdempotentHint = false,
        OpenWorldHint = true,
    };

    public static IReadOnlyList<McpServerTool> Create(
        Func<CancellationToken, ValueTask<ContentUpdate>> readContent,
        Func<string, bool, CancellationToken, Task<bool>>? open = null,
        McpToolDispatch? dispatch = null)
    {
        ArgumentNullException.ThrowIfNull(readContent);

        McpServerTool listTool = new JsonMcpTool(
            new Tool
            {
                Name = "list_announcements",
                Description = "List the current game's announcements with IDs, titles, categories and dates.",
                InputSchema = JsonMcpTool.EmptyInput,
                Annotations = ListAnnotations,
            },
            (arguments, token) => ListAnnouncementsAsync(readContent, arguments, token), dispatch);

        if (open is null) return [listTool];

        McpServerTool openTool = new JsonMcpTool(
            new Tool
            {
                Name = "open_announcement",
                Description = "Open the game's announcement in the browser using an ID from list_announcements.",
                InputSchema = OpenAnnouncementInput,
                Annotations = OpenAnnotations,
            },
            (arguments, token) => OpenAnnouncementAsync(readContent, open, arguments, token), dispatch);

        return [listTool, openTool];
    }

    private static async ValueTask<CallToolResult> ListAnnouncementsAsync(
        Func<CancellationToken, ValueTask<ContentUpdate>> readContent,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        if (arguments is { Count: > 0 })
            return JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.");

        var update = await readContent(token).ConfigureAwait(false);
        var payload = new McpAnnouncementList(
            update.AppCode ?? string.Empty,
            McpPublisher.Name(update.Publisher),
            update.Language ?? string.Empty,
            [.. ReadAnnouncements(update).Select(static item => item.Summary)]);
        return JsonMcpTool.Result(payload, AnnouncementMcpJsonContext.Default.McpAnnouncementList);
    }

    private static async ValueTask<CallToolResult> OpenAnnouncementAsync(
        Func<CancellationToken, ValueTask<ContentUpdate>> readContent,
        Func<string, bool, CancellationToken, Task<bool>> open,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        if (GetSingleString(arguments, "id") is not { Length: 64 } id ||
            id.AsSpan().ContainsAnyExcept(LowerHexDigits))
        {
            return JsonMcpTool.Error("invalid_arguments", "Provide an announcement ID returned by list_announcements.");
        }

        var update = await readContent(token).ConfigureAwait(false);
        var notice = ReadAnnouncements(update).FirstOrDefault(item => item.Summary.Id == id);
        if (notice is null)
        {
            return JsonMcpTool.Error(
                "not_found",
                "Announcement is unavailable in the current game, publisher or language. Run list_announcements again.");
        }

        return await open(notice.Url, notice.NeedsToken, token).ConfigureAwait(false)
            ? JsonMcpTool.Result(new McpOperationResult("ok"))
            : JsonMcpTool.Error("open_failed", "The browser could not open the announcement.");
    }

    private static IEnumerable<AnnouncementEntry> ReadAnnouncements(ContentUpdate update)
    {
        if (update.Content is not { } current) yield break;

        var appCode = update.AppCode ?? string.Empty;
        var publisher = McpPublisher.Name(update.Publisher);
        var language = update.Language ?? string.Empty;
        var tabs = current.AnnouncementTabs;

        for (var tabIndex = 0; tabIndex < tabs.Count; tabIndex++)
        {
            var tab = tabs[tabIndex];
            var category = tab.TabName ?? tab.TabId ?? string.Empty;
            var notices = tab.AnnouncementsOrEmpty;

            for (var index = 0; index < notices.Count; index++)
            {
                var notice = notices[index];
                if (notice.Content?.Trim() is not { Length: > 0 } title ||
                    notice.JumpUrl is not { } url ||
                    !IsAllowedLink(url))
                {
                    continue;
                }

                // ID 绑定当前上下文和条目；结果中不暴露原始链接，避免调用方跨上下文或构造任意 URL 跳转。
                var identity = JsonSerializer.SerializeToUtf8Bytes(
                    [
                        appCode,
                        publisher,
                        language,
                        tabIndex.ToString(CultureInfo.InvariantCulture),
                        category,
                        index.ToString(CultureInfo.InvariantCulture),
                        title,
                        url,
                        notice.StartTimestamp?.ToString(CultureInfo.InvariantCulture) ?? "",
                        notice.NeedToken is true ? "1" : "0",
                    ],
                    AnnouncementMcpJsonContext.Default.StringArray);
                var id = Convert.ToHexStringLower(SHA256.HashData(identity));
                var date = notice.StartTimestamp is { } timestamp &&
                           timestamp >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() &&
                           timestamp <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                    ? notice.StartsAt?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null;

                yield return new(new(id, title, category, date), url, notice.NeedToken is true);
            }
        }
    }

    // 仅允许绝对 http/https 地址，实际浏览器打开及登录态换码交由宿主处理。
    private static bool IsAllowedLink(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
        (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) ||
         string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal));

    private static string? GetSingleString(IReadOnlyDictionary<string, JsonElement>? arguments, string name) =>
        arguments is { Count: 1 } &&
        arguments.TryGetValue(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record AnnouncementEntry(McpAnnouncementSummary Summary, string Url, bool NeedsToken);
}

internal sealed record McpAnnouncementSummary(string Id, string Title, string Tab, string? Date);

internal sealed record McpAnnouncementList(
    string AppCode,
    string Publisher,
    string Language,
    McpAnnouncementSummary[] Announcements);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpAnnouncementList))]
[JsonSerializable(typeof(McpAnnouncementSummary))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class AnnouncementMcpJsonContext : JsonSerializerContext;
