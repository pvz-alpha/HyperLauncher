using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

/// <summary>提供跨宿主复用的启动器与游戏常规设置工具、解析补丁与统一写入行为；GUI 专用的开发模式与 DLL 注入门禁由 GUI 宿主扩展。</summary>
public sealed class SettingsMcpTools(
    ISettingsService settings,
    ILocalizationService localization,
    IGameCatalogService catalog,
    IGameSelectionService selection)
{
    private const int BytesPerKiB = 1024;

    private static readonly JsonElement SetLauncherSchema = JsonMcpTool.ParseSchema("""
        {
          "type":"object",
          "properties":{
            "language":{"type":"string","description":"Language tag from get_launcher_settings.available_languages.","minLength":1,"maxLength":32},
            "publisher":{"type":"string","enum":["hypergryph","gryphline"],"description":"Active publisher. Requires audit_mode=true (can be enabled in the same call)."},
            "max_parallel_downloads":{"type":"integer","minimum":1,"maximum":16,"description":"Shared maximum concurrent downloads (1-16)."},
            "download_speed_limit_kib":{"type":"integer","anyOf":[{"const":0},{"minimum":100,"maximum":20480}],"description":"Shared download speed limit in KiB/s (100-20480), or 0 for unlimited."},
            "close_to_tray":{"type":"boolean","description":"Minimize to system tray when closing the launcher window (true) or exit (false)."},
            "immersion_mode":{"type":"boolean","description":"Persistent default immersion mode preference for game home pages."},
            "reduce_motion":{"type":"boolean","description":"Reduce non-essential launcher motion while preserving fades and wallpaper video."},
            "dynamic_background_enabled":{"type":"boolean","description":"Global toggle allowing dynamic video backgrounds (true) or forcing static backgrounds and static hotspots across games (false)."},
            "dynamic_wallpaper":{"type":"boolean","description":"Home page wallpaper preference when dynamic backgrounds are enabled: animated video (true) or static image (false)."},
            "audit_mode":{"type":"boolean","description":"Enable publisher switching and channel management features."}
          },
          "minProperties":1,"additionalProperties":false
        }
        """);

    public static JsonElement GetGameSchema { get; } = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games. Omit to use the currently selected game.","minLength":1,"maxLength":64}},"additionalProperties":false}
        """);

    private static readonly JsonElement SetGameSchema = JsonMcpTool.ParseSchema("""
        {
          "type":"object",
          "properties":{
            "app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64},
            "render_mode":{"type":"string","enum":["vulkan","directx11"],"description":"Graphics API for games that support render mode (such as Endfield)."},
            "deep_profiler":{"type":"boolean","description":"Enable troubleshooting profiler arguments for supported games."},
            "launch_arguments":{"type":["string","null"],"maxLength":500,"description":"Custom command-line arguments for launching the game, or null to clear."}
          },
          "required":["app_code"],"minProperties":2,"additionalProperties":false
        }
        """);

    public IReadOnlyList<McpServerTool> Create(McpToolDispatch? dispatch = null) =>
    [
        CreateTool("get_launcher_settings",
            "Get persistent launcher settings, including active language, available language tags, active publisher ('hypergryph' or 'gryphline'), download concurrency and speed limit, close_to_tray, immersion_mode, reduce_motion, dynamic_background_enabled, dynamic_wallpaper, and audit_mode.",
            JsonMcpTool.EmptyInput, readOnly: true,
            (arguments, _) => ValueTask.FromResult(arguments is { Count: > 0 }
                ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.")
                : LauncherResult()),
            dispatch),
        CreateTool("set_launcher_settings",
            "Change one or more persistent launcher preferences (language, publisher, download concurrency/speed limit, close_to_tray, immersion_mode, reduce_motion, dynamic_background_enabled, dynamic_wallpaper, audit_mode). Changing publisher requires audit_mode=true (can be enabled in the same call). Returns the updated launcher settings.",
            SetLauncherSchema, readOnly: false,
            SetLauncherAsync,
            dispatch),
        CreateTool("get_game_settings",
            "Get render mode, troubleshooting deep profiler state, and custom launch arguments for the specified or currently selected game.",
            GetGameSchema, readOnly: true,
            (arguments, _) => ValueTask.FromResult(GetGame(arguments)),
            dispatch),
        CreateTool("set_game_settings",
            "Change render mode, troubleshooting deep profiler state, or custom launch arguments for app_code from list_games.",
            SetGameSchema, readOnly: false,
            SetGameAsync,
            dispatch),
    ];

    public McpLauncherPreferences ReadLauncher(LauncherSettings current) =>
        new(
            localization.Language,
            [.. localization.Available.Select(static locale => locale.Tag)],
            McpPublisher.Name(current.Publisher),
            current.AuditMode,
            Math.Clamp(current.MaxParallelDownloads, 1, 16),
            Math.Max(0, current.DownloadSpeedLimit / BytesPerKiB),
            current.CloseToTray,
            current.ImmersionMode,
            current.ReduceMotion,
            current.DynamicBackgroundEnabled,
            current.DynamicWallpaper);

    public static McpGamePreferences ReadGame(GameSettings current)
    {
        var known = KnownGames.ByIdentifier(current.AppCode);
        var canRender = known?.SupportsRenderMode == true;
        var canProfile = known?.SupportsDeepProfiler == true;
        return new(
            current.AppCode,
            canRender,
            canRender ? current.RenderMode == RenderMode.DirectX11 ? "directx11" : "vulkan" : null,
            canProfile,
            canProfile ? current.DeepProfiler : null,
            canProfile ? current.DeepProfilerLaunchCount : null,
            current.LaunchArguments);
    }

    /// <summary>解析目标游戏 app_code（省略时取当前选中游戏），供共享与宿主扩展的 get_game_settings 共用。</summary>
    public bool TryResolveGameForRead(
        IReadOnlyDictionary<string, JsonElement>? arguments,
        out string appCode,
        out CallToolResult? error)
    {
        appCode = string.Empty;
        error = null;
        if (arguments is null or { Count: 0 })
        {
            if (selection.CurrentGame is { } current)
            {
                appCode = current.AppCode;
                return true;
            }

            error = UnknownGame();
            return false;
        }

        if (arguments.Count != 1 || !arguments.TryGetValue("app_code", out var code) ||
            GameMcpTools.ReadString(code, 64) is not { } id)
        {
            error = InvalidSetting("app_code");
            return false;
        }

        if (catalog.Find(id) is not { } game)
        {
            error = UnknownGame();
            return false;
        }

        appCode = game.AppCode;
        return true;
    }

    public async Task<bool> UpdateLauncherAsync(
        LauncherPatch patch,
        CancellationToken token,
        Func<LauncherSettings, LauncherSettings>? applyHostSettings = null)
    {
        var auditRequired = false;
        await settings.UpdateLauncherAsync(current =>
        {
            var auditEnabled = patch.AuditMode ?? current.AuditMode;
            if (patch.Publisher is not null && !auditEnabled)
            {
                auditRequired = true;
                return current;
            }

            var updated = current with
            {
                Language = patch.Language ?? current.Language,
                Publisher = patch.Publisher ?? current.Publisher,
                AuditMode = auditEnabled,
                MaxParallelDownloads = patch.Concurrency ?? current.MaxParallelDownloads,
                DownloadSpeedLimit = patch.SpeedLimit ?? current.DownloadSpeedLimit,
                LastDownloadSpeedLimit = patch.SpeedLimit switch
                {
                    > 0 => 0,
                    0 when current.DownloadSpeedLimit > 0 => current.DownloadSpeedLimit,
                    _ => current.LastDownloadSpeedLimit,
                },
                CloseToTrayPreference = patch.CloseToTray ?? current.CloseToTrayPreference,
                ImmersionMode = patch.ImmersionMode ?? current.ImmersionMode,
                ReduceMotion = patch.ReduceMotion ?? current.ReduceMotion,
                DynamicBackgroundStartupState = patch.DynamicBackgroundEnabled switch
                {
                    true => DynamicBackgroundStartupState.Opened,
                    false => DynamicBackgroundStartupState.Closed,
                    null => current.DynamicBackgroundStartupState,
                },
                DynamicWallpaper = patch.DynamicWallpaper ?? current.DynamicWallpaper,
            };
            // 界面专用字段与通用字段一并发布，设置订阅方只收到一次完整变更。
            return applyHostSettings?.Invoke(updated) ?? updated;
        }, token).ConfigureAwait(false);
        if (auditRequired) return false;

        // 写入偏好后同步运行时词条；语言切换仍走宿主正在使用的通知流。
        if (patch.Language is { } language) await localization.SetLanguageAsync(language, token).ConfigureAwait(false);
        return true;
    }

    public static McpServerTool CreateTool(
        string name,
        string description,
        JsonElement input,
        bool readOnly,
        Func<IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<CallToolResult>> invoke,
        McpToolDispatch? dispatch) =>
        new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = input,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = readOnly,
                DestructiveHint = false,
                IdempotentHint = true,
                OpenWorldHint = false,
            },
        }, invoke, dispatch);

    public static CallToolResult InvalidSetting(string key) =>
        JsonMcpTool.Error("invalid_arguments", $"Unsupported argument or invalid value for '{key}'. See this tool's input schema.");

    public static CallToolResult UnknownGame() =>
        JsonMcpTool.Error("game_not_found", "Use an app_code from list_games.");

    private CallToolResult LauncherResult() =>
        JsonMcpTool.Result(ReadLauncher(settings.Launcher), SettingsMcpJsonContext.Default.McpLauncherPreferences);

    private CallToolResult GameResult(string appCode) =>
        JsonMcpTool.Result(ReadGame(settings.GetGame(appCode)), SettingsMcpJsonContext.Default.McpGamePreferences);

    private async ValueTask<CallToolResult> SetLauncherAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        if (arguments is not { Count: > 0 })
            return JsonMcpTool.Error("invalid_arguments", "Provide at least one launcher setting.");

        var patch = new LauncherPatch();
        foreach (var (key, value) in arguments)
        {
            if (patch.TryRead(key, value, localization)) continue;
            if (key == "language" && GameMcpTools.ReadString(value, 32) is not null)
                return JsonMcpTool.Error("invalid_arguments", "Use a language tag from get_launcher_settings.");
            return InvalidSetting(key);
        }

        return await UpdateLauncherAsync(patch, token).ConfigureAwait(false)
            ? LauncherResult()
            : JsonMcpTool.Error("audit_mode_required", "Set audit_mode to true to change publisher.");
    }

    private CallToolResult GetGame(IReadOnlyDictionary<string, JsonElement>? arguments) =>
        TryResolveGameForRead(arguments, out var appCode, out var error) ? GameResult(appCode) : error!;

    private async ValueTask<CallToolResult> SetGameAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        if (arguments is not { Count: > 1 } || !arguments.TryGetValue("app_code", out var code) ||
            GameMcpTools.ReadString(code, 64) is not { } id)
            return JsonMcpTool.Error("invalid_arguments", "Provide app_code and at least one game setting.");
        if (catalog.Find(id) is not { } game) return UnknownGame();

        var patch = new GamePatch();
        foreach (var (key, value) in arguments)
        {
            if (key != "app_code" && !patch.TryRead(key, value)) return InvalidSetting(key);
        }

        if (!patch.IsSupported(game.AppCode))
            return JsonMcpTool.Error("unsupported", "This game does not support one or more requested settings.");

        await settings.UpdateGameAsync(game.AppCode, patch.Apply, token).ConfigureAwait(false);
        return GameResult(game.AppCode);
    }

    public sealed class LauncherPatch
    {
        public LauncherRegion? Publisher { get; private set; }
        public bool? AuditMode { get; private set; }
        internal string? Language { get; private set; }
        internal int? Concurrency { get; private set; }
        internal long? SpeedLimit { get; private set; }
        internal bool? CloseToTray { get; private set; }
        internal bool? ImmersionMode { get; private set; }
        internal bool? ReduceMotion { get; private set; }
        internal bool? DynamicBackgroundEnabled { get; private set; }
        internal bool? DynamicWallpaper { get; private set; }

        public bool TryRead(string key, JsonElement value, ILocalizationService localization)
        {
            var isBoolean = value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            switch (key)
            {
                case "language" when GameMcpTools.ReadString(value, 32) is { } tag:
                    Language = localization.Available.FirstOrDefault(locale =>
                        string.Equals(locale.Tag, tag, StringComparison.OrdinalIgnoreCase))?.Tag;
                    return Language is not null;
                case "publisher" when GameMcpTools.ReadString(value, 16) is "hypergryph" or "gryphline":
                    Publisher = value.GetString() == "gryphline" ? LauncherRegion.Global : LauncherRegion.China;
                    break;
                case "max_parallel_downloads" when value.ValueKind == JsonValueKind.Number &&
                                                   value.TryGetInt32(out var count) && count is >= 1 and <= 16:
                    Concurrency = count;
                    break;
                case "download_speed_limit_kib" when value.ValueKind == JsonValueKind.Number &&
                                                     value.TryGetInt64(out var kib) && kib is 0 or >= 100 and <= 20480:
                    SpeedLimit = kib * BytesPerKiB;
                    break;
                case "close_to_tray" when isBoolean:
                    CloseToTray = value.GetBoolean();
                    break;
                case "immersion_mode" when isBoolean:
                    ImmersionMode = value.GetBoolean();
                    break;
                case "reduce_motion" when isBoolean:
                    ReduceMotion = value.GetBoolean();
                    break;
                case "dynamic_background_enabled" when isBoolean:
                    DynamicBackgroundEnabled = value.GetBoolean();
                    break;
                case "dynamic_wallpaper" when isBoolean:
                    DynamicWallpaper = value.GetBoolean();
                    break;
                case "audit_mode" when isBoolean:
                    AuditMode = value.GetBoolean();
                    break;
                default:
                    return false;
            }

            return true;
        }
    }

    public sealed class GamePatch
    {
        private RenderMode? _renderMode;
        private bool? _deepProfiler;
        private string? _launchArguments;
        private bool _setLaunchArguments;

        public bool TryRead(string key, JsonElement value)
        {
            switch (key)
            {
                case "render_mode" when GameMcpTools.ReadString(value, 16) is "vulkan" or "directx11":
                    _renderMode = value.GetString() == "vulkan" ? RenderMode.Vulkan : RenderMode.DirectX11;
                    return true;
                case "deep_profiler" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    _deepProfiler = value.GetBoolean();
                    return true;
                case "launch_arguments" when value.ValueKind == JsonValueKind.Null:
                    _launchArguments = null;
                    _setLaunchArguments = true;
                    return true;
                case "launch_arguments" when value.ValueKind == JsonValueKind.String && value.GetString() is { } args &&
                                             args.Length <= GameLaunchProfile.Default.MaxUserArgumentLength &&
                                             !args.Any(char.IsControl):
                    _launchArguments = args;
                    _setLaunchArguments = true;
                    return true;
                default:
                    return false;
            }
        }

        public bool IsSupported(string appCode)
        {
            var known = KnownGames.ByIdentifier(appCode);
            return (_renderMode is null || known?.SupportsRenderMode == true) &&
                   (_deepProfiler is null || known?.SupportsDeepProfiler == true);
        }

        public GameSettings Apply(GameSettings current) => current with
        {
            RenderMode = _renderMode ?? current.RenderMode,
            DeepProfiler = _deepProfiler ?? current.DeepProfiler,
            DeepProfilerLaunchCount = _deepProfiler is true && !current.DeepProfiler ? 0 : current.DeepProfilerLaunchCount,
            LaunchArguments = _setLaunchArguments ? _launchArguments : current.LaunchArguments,
        };
    }
}

public sealed record McpLauncherPreferences(
    string Language,
    string[] AvailableLanguages,
    string Publisher,
    bool AuditMode,
    int MaxParallelDownloads,
    long DownloadSpeedLimitKib,
    bool CloseToTray,
    bool ImmersionMode,
    bool ReduceMotion,
    bool DynamicBackgroundEnabled,
    bool DynamicWallpaper);

public sealed record McpGamePreferences(
    string AppCode,
    bool SupportsRenderMode,
    string? RenderMode,
    bool SupportsDeepProfiler,
    bool? DeepProfiler,
    int? DeepProfilerLaunchCount,
    string? LaunchArguments);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpLauncherPreferences))]
[JsonSerializable(typeof(McpGamePreferences))]
internal sealed partial class SettingsMcpJsonContext : JsonSerializerContext;
