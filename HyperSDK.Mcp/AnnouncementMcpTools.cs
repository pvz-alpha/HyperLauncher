using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

/// <summary>经 ID 校验后的公告定位目标，使用原始页签和条目索引避免同名或过滤行错位。</summary>
public readonly record struct AnnouncementLocation(ContentUpdate Update, int TabIndex, int ItemIndex);

/// <summary>提供与宿主无关的游戏公告查询及可选打开、定位工具。</summary>
public static class AnnouncementMcpTools
{
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    private static readonly JsonElement ListWithAppCodeInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games. Omit to use the currently selected game.","minLength":1,"maxLength":64}},"additionalProperties":false}
        """);

    private static readonly JsonElement OpenAnnouncementInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"id":{"type":"string","description":"Item ID returned by list_announcements.","pattern":"^[0-9a-f]{64}$"}},"required":["id"],"additionalProperties":false}
        """);

    private static readonly JsonElement OpenOrLocateAnnouncementInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"id":{"type":"string","description":"Item ID returned by list_announcements.","pattern":"^[0-9a-f]{64}$"},"action":{"type":"string","enum":["open","locate"],"description":"Use 'open' (default) to open the item in the browser, or 'locate' to switch to its tab, scroll to it, and highlight it in the launcher."}},"required":["id"],"additionalProperties":false}
        """);

    private static readonly JsonElement OpenAnnouncementWithAppCodeInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"id":{"type":"string","description":"Item ID returned by list_announcements.","pattern":"^[0-9a-f]{64}$"},"app_code":{"type":"string","description":"Optional game app_code from list_games when opening an item listed for a non-selected game. Omit for the currently selected game.","minLength":1,"maxLength":64}},"required":["id"],"additionalProperties":false}
        """);

    private static readonly JsonElement OpenOrLocateAnnouncementWithAppCodeInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"id":{"type":"string","description":"Item ID returned by list_announcements.","pattern":"^[0-9a-f]{64}$"},"action":{"type":"string","enum":["open","locate"],"description":"Use 'open' (default) to open the item in the browser, or 'locate' to switch to its tab, scroll to it, and highlight it in the launcher."},"app_code":{"type":"string","description":"Optional game app_code from list_games when opening an item listed for a non-selected game. Omit for the currently selected game; action='locate' requires the game to be selected.","minLength":1,"maxLength":64}},"required":["id"],"additionalProperties":false}
        """);

    private static readonly ToolAnnotations ListAnnotations = new()
    {
        ReadOnlyHint = true,
        IdempotentHint = true,
        OpenWorldHint = true,
    };

    private static readonly ToolAnnotations OpenAnnotations = new()
    {
        ReadOnlyHint = false,
        DestructiveHint = false,
        IdempotentHint = false,
        OpenWorldHint = true,
    };

    /// <summary>基于 SDK 服务创建公告查询、打开与可选定位工具；支持通过可选 app_code 查询非当前选中游戏。</summary>
    public static IReadOnlyList<McpServerTool> Create(
        IGameCatalogService catalog,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        IContentService content,
        Func<string, bool, CancellationToken, Task<bool>>? open = null,
        McpToolDispatch? dispatch = null,
        Func<AnnouncementLocation, CancellationToken, Task<McpOperationResult>>? locate = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(content);

        return CreateCore(
            readContent: (requestedAppCode, locateOnly, token) =>
                ReadFromServicesAsync(catalog, selection, settings, localization, content, requestedAppCode, locateOnly, token),
            allowAppCode: true,
            open: open,
            dispatch: dispatch,
            locate: locate);
    }

    public static IReadOnlyList<McpServerTool> Create(
        Func<CancellationToken, ValueTask<ContentUpdate>> readContent,
        Func<string, bool, CancellationToken, Task<bool>>? open = null,
        McpToolDispatch? dispatch = null,
        Func<AnnouncementLocation, CancellationToken, Task<McpOperationResult>>? locate = null)
    {
        ArgumentNullException.ThrowIfNull(readContent);

        return CreateCore(
            readContent: async (_, _, token) => await readContent(token).ConfigureAwait(false),
            allowAppCode: false,
            open: open,
            dispatch: dispatch,
            locate: locate);
    }

    private static IReadOnlyList<McpServerTool> CreateCore(
        Func<string?, bool, CancellationToken, ValueTask<McpLoadResult<ContentUpdate>>> readContent,
        bool allowAppCode,
        Func<string, bool, CancellationToken, Task<bool>>? open,
        McpToolDispatch? dispatch,
        Func<AnnouncementLocation, CancellationToken, Task<McpOperationResult>>? locate)
    {
        McpServerTool listTool = new JsonMcpTool(
            new Tool
            {
                Name = "list_announcements",
                Description = allowAppCode
                    ? "List announcements, news, and information items from all tabs for the selected or specified game (optional app_code from list_games), returning item IDs, titles, tab names, and dates. Pass an item's id to open_announcement. For announcement carousel images, use get_game_home_content."
                    : "List the current game's announcements, news, and information from all tabs, with item IDs, titles, tab names, and dates. Pass an item's id to open_announcement.",
                InputSchema = allowAppCode ? ListWithAppCodeInput : JsonMcpTool.EmptyInput,
                Annotations = ListAnnotations,
            },
            (arguments, token) => ListAnnouncementsAsync(readContent, allowAppCode, arguments, token), dispatch);

        if (open is null) return [listTool];

        // 仅当宿主提供定位回调时公布 action=locate，保持无界面宿主协议简洁。
        var supportsLocate = locate is not null;
        var openSchema = (allowAppCode, supportsLocate) switch
        {
            (true, true) => OpenOrLocateAnnouncementWithAppCodeInput,
            (true, false) => OpenAnnouncementWithAppCodeInput,
            (false, true) => OpenOrLocateAnnouncementInput,
            (false, false) => OpenAnnouncementInput,
        };
        var openDescription = (allowAppCode, supportsLocate) switch
        {
            (true, true) => "Open an announcement, news story, or information item in the user's browser (action='open', default), or switch to its tab, scroll to it, and highlight it in the launcher's notice panel (action='locate'), using its id from list_announcements. For items from a non-selected game, pass app_code with action='open', or call select_game first before action='locate'.",
            (true, false) => "Open an announcement, news story, or information item in the user's browser using its id from list_announcements. Pass optional app_code if the item was listed for a non-selected game.",
            (false, true) => "Open an announcement, news story, or information item in the browser (action='open', default), or switch to its tab, scroll to it, and highlight it in the launcher (action='locate'), using its id from list_announcements.",
            (false, false) => "Open an announcement, news story, or information item in the browser using its id from list_announcements.",
        };

        McpServerTool openTool = new JsonMcpTool(
            new Tool
            {
                Name = "open_announcement",
                Description = openDescription,
                InputSchema = openSchema,
                Annotations = OpenAnnotations,
            },
            (arguments, token) => OpenAnnouncementAsync(readContent, allowAppCode, open, locate, arguments, token), dispatch);

        return [listTool, openTool];
    }

    private static async ValueTask<McpLoadResult<ContentUpdate>> ReadFromServicesAsync(
        IGameCatalogService catalog,
        IGameSelectionService selection,
        ISettingsService settings,
        ILocalizationService localization,
        IContentService content,
        string? requestedAppCode,
        bool locateOnly,
        CancellationToken token)
    {
        if (locateOnly)
        {
            if (requestedAppCode is not null)
            {
                if (catalog.Find(requestedAppCode) is not { } requestedGame)
                    return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games for the active publisher.");
                if (!string.Equals(selection.CurrentGame?.AppCode, requestedGame.AppCode, StringComparison.Ordinal))
                {
                    return JsonMcpTool.Error("not_selected",
                        "Locating an announcement in the launcher requires that game to be selected. Call select_game first, or use action='open' with app_code to open it in the browser.");
                }
            }

            return McpContentSnapshot.ReadCurrent(selection, settings, localization, content);
        }

        return await McpContentSnapshot.LoadAsync(
            catalog, selection, settings, localization, content, requestedAppCode, token, requireContent: false)
            .ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> ListAnnouncementsAsync(
        Func<string?, bool, CancellationToken, ValueTask<McpLoadResult<ContentUpdate>>> readContent,
        bool allowAppCode,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        string? requestedAppCode = null;
        if (arguments is { Count: > 0 })
        {
            if (!allowAppCode || arguments.Count != 1 ||
                !arguments.TryGetValue("app_code", out var value) ||
                (requestedAppCode = GameMcpTools.ReadString(value, 64)) is null)
            {
                return JsonMcpTool.Error("invalid_arguments",
                    allowAppCode
                        ? "Provide only an optional app_code from list_games."
                        : "This tool takes no arguments.");
            }
        }

        return await readContent(requestedAppCode, false, token).ConfigureAwait(false) switch
        {
            CallToolResult error => error,
            ContentUpdate update => JsonMcpTool.Result(
                new McpAnnouncementList(
                    update.AppCode ?? string.Empty,
                    McpPublisher.Name(update.Publisher),
                    update.Language ?? string.Empty,
                    [.. ReadAnnouncements(update).Select(static item => item.Summary)]),
                AnnouncementMcpJsonContext.Default.McpAnnouncementList),
        };
    }

    private static async ValueTask<CallToolResult> OpenAnnouncementAsync(
        Func<string?, bool, CancellationToken, ValueTask<McpLoadResult<ContentUpdate>>> readContent,
        bool allowAppCode,
        Func<string, bool, CancellationToken, Task<bool>> open,
        Func<AnnouncementLocation, CancellationToken, Task<McpOperationResult>>? locate,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        var allowLocate = locate is not null;
        if (!TryParseOpenArguments(arguments, allowLocate, allowAppCode, out var id, out var locateAction, out var requestedAppCode))
        {
            return JsonMcpTool.Error(
                "invalid_arguments",
                (allowLocate, allowAppCode) switch
                {
                    (true, true) => "Provide an item id from list_announcements, optional action ('open' or 'locate'), and optional app_code, with no other arguments.",
                    (true, false) => "Provide an item ID from list_announcements and an optional action ('open' or 'locate'), with no other arguments.",
                    (false, true) => "Provide an item id from list_announcements and an optional app_code, with no other arguments.",
                    (false, false) => "Provide an item ID returned by list_announcements.",
                });
        }

        return await readContent(requestedAppCode, locateAction, token).ConfigureAwait(false) switch
        {
            CallToolResult error => error,
            ContentUpdate update => await ExecuteOpenAnnouncementAsync(
                update, id, locateAction, allowAppCode, open, locate, token).ConfigureAwait(false),
        };
    }

    private static async ValueTask<CallToolResult> ExecuteOpenAnnouncementAsync(
        ContentUpdate update,
        string id,
        bool locateAction,
        bool allowAppCode,
        Func<string, bool, CancellationToken, Task<bool>> open,
        Func<AnnouncementLocation, CancellationToken, Task<McpOperationResult>>? locate,
        CancellationToken token)
    {

        var notice = ReadAnnouncements(update).FirstOrDefault(item => item.Summary.Id == id);
        if (notice is null)
        {
            return JsonMcpTool.Error(
                "not_found",
                allowAppCode
                    ? "Notice item is unavailable in the requested game, publisher, or language. Run list_announcements again (or pass app_code with action='open' if the item belongs to another game)."
                    : "Notice item is unavailable in the current game, publisher or language. Run list_announcements again.");
        }

        if (locateAction && locate is not null)
        {
            // 定位分支只传递当前快照与原始索引，不触发浏览器链接打开。
            var result = await locate(new(update, notice.TabIndex, notice.ItemIndex), token).ConfigureAwait(false);
            return JsonMcpTool.Result(result);
        }

        return await open(notice.Url, notice.NeedsToken, token).ConfigureAwait(false)
            ? JsonMcpTool.Result(new McpOperationResult("ok"))
            : JsonMcpTool.Error("open_failed", "The browser could not open the selected item.");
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

                yield return new(new(id, title, category, date), url, notice.NeedToken is true, tabIndex, index);
            }
        }
    }

    // 仅允许绝对 http/https 地址，实际浏览器打开及登录态换码交由宿主处理。
    private static bool IsAllowedLink(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
        (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) ||
         string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal));

    private static bool TryParseOpenArguments(
        IReadOnlyDictionary<string, JsonElement>? arguments,
        bool allowLocate,
        bool allowAppCode,
        out string id,
        out bool locateAction,
        out string? appCode)
    {
        id = string.Empty;
        locateAction = false;
        appCode = null;
        if (arguments is null or { Count: 0 }) return false;

        var hasId = false;
        foreach (var (key, value) in arguments)
        {
            switch (key)
            {
                case "id" when value.ValueKind == JsonValueKind.String &&
                               value.GetString() is { Length: 64 } parsedId &&
                               !parsedId.AsSpan().ContainsAnyExcept(LowerHexDigits):
                    id = parsedId;
                    hasId = true;
                    break;
                case "action" when allowLocate && value.ValueKind == JsonValueKind.String &&
                                   value.GetString() is "open" or "locate":
                    locateAction = value.GetString() == "locate";
                    break;
                case "app_code" when allowAppCode && GameMcpTools.ReadString(value, 64) is { } parsedAppCode:
                    appCode = parsedAppCode;
                    break;
                default:
                    return false;
            }
        }

        return hasId;
    }

    private sealed record AnnouncementEntry(
        McpAnnouncementSummary Summary,
        string Url,
        bool NeedsToken,
        int TabIndex,
        int ItemIndex);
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
