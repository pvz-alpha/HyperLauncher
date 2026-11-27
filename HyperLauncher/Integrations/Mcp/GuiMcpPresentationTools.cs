using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Avalonia.Threading;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Shell;
using HyperLauncher.Mcp;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpPresentationTools(
    ISettingsService settings,
    IGameSelectionService selection,
    IContentService content,
    ILocalizationService localization,
    INavigationService navigation,
    ContentLinkService links)
{
    private static readonly JsonElement NoInput = Schema("""
        {"type":"object","additionalProperties":false}
        """);

    private static readonly JsonElement WallpaperInput = Schema("""
        {"type":"object","properties":{"mode":{"type":"string","enum":["static","dynamic"]}},"required":["mode"],"additionalProperties":false}
        """);

    private static readonly JsonElement NavigationInput = Schema("""
        {"type":"object","properties":{"page":{"type":"string","enum":["game_home","all_games"]}},"required":["page"],"additionalProperties":false}
        """);

    private static readonly JsonElement AnnouncementInput = Schema("""
        {"type":"object","properties":{"id":{"type":"string","description":"ID returned by list_announcements.","pattern":"^[0-9a-f]{64}$"}},"required":["id"],"additionalProperties":false}
        """);

    public IReadOnlyList<McpServerTool> Create() =>
    [
        ReadOnlyTool("get_launcher_view", "Get the active page and game, the wallpaper preference, and whether a video is offered.",
            ReadLauncherView, GuiMcpJsonContext.Default.LauncherViewPayload),
        CreateTool("set_wallpaper_mode", "Set the launcher's wallpaper preference to static or dynamic.", WallpaperInput,
            SetWallpaperAsync),
        CreateTool("navigate_launcher", "Show the game home page or the all-games catalogue.", NavigationInput,
            NavigateAsync),
        ReadOnlyTool("list_announcements", "List the current game's announcements with IDs, titles, categories and dates.",
            () =>
            {
                var update = ReadCurrentContent();
                return new AnnouncementListPayload(update.AppCode, PublisherName(update.Publisher), update.Language,
                    [.. ReadAnnouncements(update).Select(item => item.Summary)]);
            }, GuiMcpJsonContext.Default.AnnouncementListPayload),
        CreateTool("open_announcement", "Open the game's announcement in the browser using an ID from list_announcements.",
            AnnouncementInput, OpenAnnouncementAsync, opensBrowser: true),
    ];

    private static McpServerTool ReadOnlyTool<T>(string name, string description, Func<T> read,
        JsonTypeInfo<T> typeInfo) =>
        new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = NoInput,
            Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
        }, async (arguments, token) => arguments is { Count: > 0 }
            ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.")
            : JsonMcpTool.Result(await OnUiAsync(read, token).ConfigureAwait(false), typeInfo));

    private static McpServerTool CreateTool(string name, string description, JsonElement input,
        Func<IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<CallToolResult>> handler,
        bool opensBrowser = false) =>
        new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = input,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false,
                DestructiveHint = false,
                IdempotentHint = !opensBrowser,
                OpenWorldHint = opensBrowser,
            },
        }, handler);

    private async ValueTask<CallToolResult> SetWallpaperAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        var mode = GetString(arguments, "mode");
        if (mode is not ("dynamic" or "static"))
            return JsonMcpTool.Error("invalid_arguments", "Provide mode as 'static' or 'dynamic'.");

        var dynamicWallpaper = mode == "dynamic";
        // 沿用设置通知，主页使用原有动画并保留没有视频的游戏的静态背景。
        var update = await OnUiAsync(() =>
            settings.Launcher.DynamicWallpaper == dynamicWallpaper ? Task.CompletedTask :
            settings.UpdateLauncherAsync(value => value with { DynamicWallpaper = dynamicWallpaper }, token), token)
            .ConfigureAwait(false);
        await update.ConfigureAwait(false);
        var view = await OnUiAsync(ReadLauncherView, token).ConfigureAwait(false);
        return JsonMcpTool.Result(view, GuiMcpJsonContext.Default.LauncherViewPayload);
    }

    private async ValueTask<CallToolResult> NavigateAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        var page = GetString(arguments, "page");
        if (page is not ("game_home" or "all_games"))
            return JsonMcpTool.Error("invalid_arguments", "Provide page as 'game_home' or 'all_games'.");

        var current = await OnUiAsync(() =>
        {
            navigation.NavigateTo(page == "all_games" ? AppPage.AllGames : AppPage.GameHome);
            return PageName(navigation.CurrentPage);
        }, token).ConfigureAwait(false);
        return JsonMcpTool.Result(current == page
            ? new McpOperationResult("ok")
            : new McpOperationResult("accepted", "Use get_launcher_view to check the page after navigation."));
    }

    private async ValueTask<CallToolResult> OpenAnnouncementAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        if (GetString(arguments, "id") is not { Length: 64 } id || !id.All(char.IsAsciiHexDigitLower))
            return JsonMcpTool.Error("invalid_arguments", "Provide an announcement ID returned by list_announcements.");

        var notice = await OnUiAsync(() => ReadAnnouncements(ReadCurrentContent())
            .FirstOrDefault(item => item.Summary.Id == id), token).ConfigureAwait(false);
        if (notice is null)
            return JsonMcpTool.Error("not_found", "Announcement is unavailable in the current game, publisher or language. Run list_announcements again.");

        return await links.TryOpenAsync(notice.Url, notice.NeedsToken, token).ConfigureAwait(false)
            ? JsonMcpTool.Result(new McpOperationResult("ok"))
            : JsonMcpTool.Error("open_failed", "The browser could not open the announcement.");
    }

    private LauncherViewPayload ReadLauncherView()
    {
        var update = ReadCurrentContent();
        return new(update.AppCode, PageName(navigation.CurrentPage),
            settings.Launcher.DynamicWallpaper ? "dynamic" : "static",
            update.Content?.Images.BackgroundVideo is not null);
    }

    private ContentUpdate ReadCurrentContent()
    {
        var selected = selection.CurrentGame?.AppCode ?? string.Empty;
        var publisher = settings.Launcher.Publisher;
        var language = localization.Language;
        var update = content.CurrentUpdate;
        return update.AppCode == selected && update.Publisher == publisher &&
               string.Equals(update.Language, language, StringComparison.OrdinalIgnoreCase)
            ? update
            : new(selected, language, null, publisher);
    }

    private static IEnumerable<AnnouncementEntry> ReadAnnouncements(ContentUpdate update)
    {
        if (update.Content is not { } current) yield break;
        var publisher = PublisherName(update.Publisher);
        var tabs = current.AnnouncementTabs;
        for (var tabIndex = 0; tabIndex < tabs.Count; tabIndex++)
        {
            var tab = tabs[tabIndex];
            var category = tab.TabName ?? tab.TabId ?? string.Empty;
            var notices = tab.AnnouncementsOrEmpty;
            for (var index = 0; index < notices.Count; index++)
            {
                var notice = notices[index];
                if (notice.Content?.Trim() is not { Length: > 0 } title || notice.JumpUrl is not { } url ||
                    !SafeLink.IsAllowed(url)) continue;

                // ID 绑定当前上下文和条目，客户端拿不到跳转地址，也无法用已失效的 ID 跳转。
                var identity = JsonSerializer.SerializeToUtf8Bytes(
                    [update.AppCode, publisher, update.Language, tabIndex.ToString(CultureInfo.InvariantCulture), category,
                     index.ToString(CultureInfo.InvariantCulture), title, url,
                     notice.StartTimestamp?.ToString(CultureInfo.InvariantCulture) ?? "", notice.NeedToken is true ? "1" : "0"],
                    GuiMcpJsonContext.Default.StringArray);
                var id = Convert.ToHexStringLower(SHA256.HashData(identity));
                var date = notice.StartTimestamp is { } timestamp && timestamp >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() &&
                           timestamp <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                    ? notice.StartsAt?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                yield return new(new(id, title, category, date), url, notice.NeedToken is true);
            }
        }
    }

    private static string? GetString(IReadOnlyDictionary<string, JsonElement>? arguments, string name) =>
        arguments is { Count: 1 } && arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static Task<T> OnUiAsync<T>(Func<T> callback, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(callback, DispatcherPriority.Background, token).GetTask();

    private static string PageName(AppPage page) => page switch
    {
        AppPage.AllGames => "all_games",
        AppPage.GameHome => "game_home",
        _ => "not_available",
    };

    private static string PublisherName(LauncherRegion publisher) =>
        publisher == LauncherRegion.Global ? "gryphline" : "hypergryph";

    private static JsonElement Schema(string schema)
    {
        using var document = JsonDocument.Parse(schema);
        return document.RootElement.Clone();
    }

    private sealed record AnnouncementEntry(AnnouncementSummary Summary, string Url, bool NeedsToken);
}

internal sealed record LauncherViewPayload(string SelectedGame, string Page, string WallpaperMode, bool DynamicWallpaperAvailable);
internal sealed record AnnouncementSummary(string Id, string Title, string Tab, string? Date);
internal sealed record AnnouncementListPayload(string AppCode, string Publisher, string Language, AnnouncementSummary[] Announcements);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LauncherViewPayload))]
[JsonSerializable(typeof(AnnouncementListPayload))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class GuiMcpJsonContext : JsonSerializerContext;
