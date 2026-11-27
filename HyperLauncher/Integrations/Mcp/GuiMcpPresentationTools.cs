using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Shell;
using HyperLauncher.Mcp;
using HyperLauncher.ViewModels.Home;
using HyperLauncher.ViewModels.Shell;
using HyperSDK.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpPresentationTools(
    ISettingsService settings,
    IGameSelectionService selection,
    IContentService content,
    ILocalizationService localization,
    INavigationService navigation,
    IDialogService dialogs,
    ContentLinkService links,
    GameHomeViewModel home,
    NoticePanelViewModel notices)
{
    private static readonly JsonElement WallpaperInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"mode":{"type":"string","enum":["static","dynamic"]}},"required":["mode"],"additionalProperties":false}
        """);

    private static readonly JsonElement NavigationInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"page":{"type":"string","enum":["game_home","all_games"]}},"required":["page"],"additionalProperties":false}
        """);

    private static readonly JsonElement ImmersionInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"enabled":{"type":"boolean"}},"required":["enabled"],"additionalProperties":false}
        """);

    private int _noticeLocationRequest;

    public IReadOnlyList<McpServerTool> Create() =>
    [
        new JsonMcpTool(new Tool
        {
            Name = "get_launcher_view",
            Description = "Get the active page and game, wallpaper state, and whether immersion mode and the character dashboard are active.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
        }, (arguments, _) => ValueTask.FromResult(arguments is { Count: > 0 }
            ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.")
            : JsonMcpTool.Result(ReadLauncherView(), GuiMcpJsonContext.Default.LauncherViewPayload)), GuiMcpDispatch.InvokeAsync),
        CreateTool("set_wallpaper_mode", "Set the launcher's wallpaper preference to static or dynamic.", WallpaperInput,
            SetWallpaperAsync),
        CreateTool("navigate_launcher", "Show the game home page or the all-games catalogue.", NavigationInput,
            NavigateAsync),
        CreateTool("set_immersion_mode", "Enter or exit immersion mode on the current game home page for this visit.",
            ImmersionInput, (arguments, _) => ValueTask.FromResult(SetImmersion(arguments)), GuiMcpDispatch.InvokeAsync),
        new JsonMcpTool(new Tool
        {
            Name = "open_top_up_center",
            Description = "Open the official top-up center for the current game home page in the browser. This only opens the page.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false,
                DestructiveHint = false,
                IdempotentHint = false,
                OpenWorldHint = true,
            },
        }, OpenTopUpCenterAsync, GuiMcpDispatch.InvokeAsync),
        new JsonMcpTool(new Tool
        {
            Name = "open_version_info",
            Description = "Open the version information link below the version logo on the current game home page in the browser.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false,
                DestructiveHint = false,
                IdempotentHint = false,
                OpenWorldHint = true,
            },
        }, OpenVersionInfoAsync, GuiMcpDispatch.InvokeAsync),
        .. AnnouncementMcpTools.Create(_ => ValueTask.FromResult(ReadCurrentContent()),
            links.TryOpenAsync, GuiMcpDispatch.InvokeAsync, LocateAnnouncementAsync),
    ];

    private static McpServerTool CreateTool(string name, string description, JsonElement input,
        Func<IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<CallToolResult>> handler,
        McpToolDispatch? dispatch = null) =>
        new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = input,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = false,
                DestructiveHint = false,
                IdempotentHint = true,
                OpenWorldHint = false,
            },
        }, handler, dispatch);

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

    private CallToolResult SetImmersion(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments is not { Count: 1 } || !arguments.TryGetValue("enabled", out var enabled) ||
            enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return JsonMcpTool.Error("invalid_arguments", "Provide enabled as true or false.");
        if (GuiMcpOperations.GetWindow()?.DataContext is not MainViewModel shell)
            return JsonMcpTool.Error("unavailable", "The launcher window is unavailable.");
        if (navigation.CurrentPage != AppPage.GameHome || shell.CurrentPage != AppPage.GameHome)
            return JsonMcpTool.Error("invalid_state", "Show the game home page before setting immersion mode.");

        shell.SetImmersion(enabled.GetBoolean());
        return JsonMcpTool.Result(ReadLauncherView(), GuiMcpJsonContext.Default.LauncherViewPayload);
    }

    private async ValueTask<CallToolResult> OpenTopUpCenterAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        if (arguments is { Count: > 0 })
            return JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.");
        if (GuiMcpOperations.GetWindow()?.DataContext is not MainViewModel shell)
            return JsonMcpTool.Error("unavailable", "The launcher window is unavailable.");
        return await shell.TryOpenTopUpAsync(token).ConfigureAwait(false) switch
        {
            true => JsonMcpTool.Result(new McpOperationResult("ok")),
            false => JsonMcpTool.Error("open_failed", "The launcher could not open the top-up center in the browser."),
            null => JsonMcpTool.Error("unavailable", "The current game home page has no official top-up center link."),
        };
    }

    private async ValueTask<CallToolResult> OpenVersionInfoAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        if (arguments is { Count: > 0 })
            return JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.");
        if (GuiMcpOperations.GetWindow()?.DataContext is not MainViewModel shell)
            return JsonMcpTool.Error("unavailable", "The launcher window is unavailable.");
        if (navigation.CurrentPage != AppPage.GameHome || shell.CurrentPage != AppPage.GameHome)
            return JsonMcpTool.Error("unavailable", "Version info is only available on the game home page.");
        if (shell.IsImmersion)
            return JsonMcpTool.Error("unavailable", "Version info is hidden while immersion mode is active.");
        return await home.TryOpenHotspotAsync(token).ConfigureAwait(false) switch
        {
            true => JsonMcpTool.Result(new McpOperationResult("ok")),
            false => JsonMcpTool.Error("open_failed", "The launcher could not open the version info page in the browser."),
            null => JsonMcpTool.Error("unavailable", "No version info link is available on the current game home page."),
        };
    }

    private async Task<McpOperationResult> LocateAnnouncementAsync(AnnouncementLocation location, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (GuiMcpOperations.GetWindow() is not { DataContext: MainViewModel shell } window)
            return new("unavailable", "The launcher window is unavailable.");
        if (dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation)
            return new("busy", "Close the current launcher dialog before locating an announcement.");
        if (selection.CurrentGame is not { Show404Page: not true, AppCode.Length: > 0 })
            return new("unavailable", "The notice panel is unavailable for the current game.");

        var request = ++_noticeLocationRequest;
        if (navigation.CurrentPage == AppPage.AllGames)
            navigation.NavigateTo(AppPage.GameHome);

        // 等全部游戏页的退场，以及主页恢复本次沉浸状态的通知完成，再定位。
        for (var frame = 0; frame < 25 &&
            (navigation.CurrentPage == AppPage.AllGames || shell.CurrentPage == AppPage.AllGames); frame++)
            await Task.Delay(16, token).ConfigureAwait(true);

        token.ThrowIfCancellationRequested();
        if (request != _noticeLocationRequest)
            return new("unavailable", "A newer announcement location request took precedence.");
        if (ReadCurrentContent() != location.Update)
            return new("not_found", "Notice item is unavailable in the current game, publisher or language. Run list_announcements again.");
        if (navigation.CurrentPage != AppPage.GameHome || shell.CurrentPage != AppPage.GameHome)
            return new("unavailable", "The game home page is unavailable.");
        if (dialogs.CurrentRequest is not null || dialogs.HasPendingConfirmation)
            return new("busy", "Close the current launcher dialog before locating an announcement.");
        if (!notices.TryLocate(location.Update, location.TabIndex, location.ItemIndex))
            return new("unavailable", "The selected notice item is not displayed in the notice panel.");

        shell.SetImmersion(false);
        if (!window.IsVisible || window.WindowState == WindowState.Minimized)
            window.ShowAndActivate();
        return new("ok");
    }

    private LauncherViewPayload ReadLauncherView()
    {
        var update = ReadCurrentContent();
        var page = navigation.CurrentPage;
        var shell = GuiMcpOperations.GetWindow()?.DataContext as MainViewModel;
        var isHome = page == AppPage.GameHome && shell?.CurrentPage == AppPage.GameHome;
        return new(update.AppCode, PageName(page),
            settings.Launcher.DynamicWallpaper ? "dynamic" : "static",
            update.Content?.Images.BackgroundVideo is not null,
            isHome && shell?.IsImmersion == true, isHome && home.IsDashboardPanelVisible);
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
}

internal sealed record LauncherViewPayload(string SelectedGame, string Page, string WallpaperMode, bool DynamicWallpaperAvailable,
    bool ImmersionMode, bool DashboardOpen);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LauncherViewPayload))]
internal sealed partial class GuiMcpJsonContext : JsonSerializerContext;
