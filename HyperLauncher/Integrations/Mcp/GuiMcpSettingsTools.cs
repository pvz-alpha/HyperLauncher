using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperLauncher.Services.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

/// <summary>在共享设置工具之上保留 GUI 专用的开发模式、DLL 注入门禁和游戏设置弹窗入口。</summary>
internal sealed class GuiMcpSettingsTools(
    ISettingsService settings,
    ILocalizationService localization,
    IGameSelectionService selection,
    IGameCatalogService catalog,
    IDialogService dialogs,
    SettingsMcpTools shared)
{
    private const int MaxInjectionDllItems = 64;
    private const int MaxDllPathLength = 512;
    private static readonly SearchValues<char> LowerHexChars = SearchValues.Create("0123456789abcdef");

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
            "audit_mode":{"type":"boolean","description":"Enable publisher switching and channel management features."},
            "dev_mode":{"type":"boolean","description":"Development settings (such as DLL injection) are visible and editable when audit_mode is also true."}
          },
          "minProperties":1,"additionalProperties":false
        }
        """);

    private static readonly JsonElement SetGameSchema = JsonMcpTool.ParseSchema("""
        {
          "type":"object",
          "properties":{
            "app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64},
            "render_mode":{"type":"string","enum":["vulkan","directx11"],"description":"Graphics API for games that support render mode (such as Endfield)."},
            "deep_profiler":{"type":"boolean","description":"Enable troubleshooting profiler arguments for supported games."},
            "launch_arguments":{"type":["string","null"],"maxLength":500,"description":"Custom command-line arguments for a manual launch in HyperLauncher, or null to clear."},
            "injection_enabled":{"type":"boolean","description":"Enable or disable DLL injection while both audit_mode and dev_mode are enabled."},
            "injection_method":{"type":"string","enum":["remote_thread","thread_context"],"description":"DLL injection method while both audit_mode and dev_mode are enabled."},
            "add_injection_dll_paths":{
              "type":"array",
              "minItems":1,
              "maxItems":64,
              "items":{"type":"string","minLength":5,"maxLength":512},
              "description":"Add existing local absolute .dll file paths while both audit_mode and dev_mode are enabled."
            },
            "remove_injection_dll_ids":{
              "type":"array",
              "minItems":1,
              "items":{"type":"string","pattern":"^[0-9a-f]{64}$"},
              "description":"Remove previously configured DLL entries by opaque ID from get_game_settings while both audit_mode and dev_mode are enabled."
            }
          },
          "required":["app_code"],"minProperties":2,"additionalProperties":false
        }
        """);

    private static readonly JsonElement OpenGameSettingsSchema = JsonMcpTool.ParseSchema("""
        {
          "type":"object",
          "properties":{
            "app_code":{"type":"string","description":"Canonical game app_code from list_games. Omit to use the currently selected game.","minLength":1,"maxLength":64},
            "page":{"type":"string","enum":["management","advanced","logs","development"],"description":"Settings tab to open (default 'management'). 'development' requires both audit_mode and dev_mode; 'logs' requires a game with log support."}
          },
          "additionalProperties":false
        }
        """);

    public IReadOnlyList<McpServerTool> Create() =>
    [
        SettingsMcpTools.CreateTool("get_launcher_settings",
            "Get persistent launcher settings, including active language, available language tags, active publisher ('hypergryph' or 'gryphline'), download concurrency and speed limit, close_to_tray, immersion_mode, reduce_motion, dynamic_background_enabled, dynamic_wallpaper, audit_mode, and dev_mode.",
            JsonMcpTool.EmptyInput, readOnly: true,
            (arguments, _) => ValueTask.FromResult(arguments is { Count: > 0 }
                ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.")
                : ReadLauncherSettings()),
            GuiMcpDispatch.InvokeAsync),
        SettingsMcpTools.CreateTool("set_launcher_settings",
            "Change one or more persistent launcher preferences (language, publisher, download concurrency/speed limit, close_to_tray, immersion_mode, reduce_motion, dynamic_background_enabled, dynamic_wallpaper, audit_mode, dev_mode). Changing publisher requires audit_mode=true (can be enabled in the same call). Returns the updated launcher settings.",
            SetLauncherSchema, readOnly: false,
            SetLauncherSettingsAsync,
            GuiMcpDispatch.InvokeAsync),
        SettingsMcpTools.CreateTool("get_game_settings",
            "Get settings for the specified or currently selected game (render mode, deep profiler state, custom launch arguments, and—when both audit_mode and dev_mode are enabled—DLL injection status, method, and configured DLL entries with opaque IDs).",
            SettingsMcpTools.GetGameSchema, readOnly: true,
            (arguments, _) => ValueTask.FromResult(GetGameSettings(arguments)),
            GuiMcpDispatch.InvokeAsync),
        SettingsMcpTools.CreateTool("set_game_settings",
            "Change per-game settings for app_code from list_games (render_mode and deep_profiler where supported, custom launch_arguments, and DLL injection settings while both audit_mode and dev_mode are enabled). Use open_game_settings to open settings pages in HyperLauncher.",
            SetGameSchema, readOnly: false,
            SetGameSettingsAsync,
            GuiMcpDispatch.InvokeAsync),
        SettingsMcpTools.CreateTool("open_game_settings",
            "Open a settings tab ('management', 'advanced', 'logs', or 'development') for the specified or currently selected game in HyperLauncher. The 'development' tab requires both audit_mode and dev_mode.",
            OpenGameSettingsSchema, readOnly: false,
            (arguments, _) => ValueTask.FromResult(OpenGameSettings(arguments)),
            GuiMcpDispatch.InvokeAsync),
    ];

    private CallToolResult ReadLauncherSettings()
    {
        var current = settings.Launcher;
        var preferences = shared.ReadLauncher(current);
        var payload = new McpLauncherSettings(
            preferences.Language,
            preferences.AvailableLanguages,
            preferences.Publisher,
            preferences.AuditMode,
            current.DevMode,
            preferences.MaxParallelDownloads,
            preferences.DownloadSpeedLimitKib,
            preferences.CloseToTray,
            preferences.ImmersionMode,
            preferences.ReduceMotion,
            preferences.DynamicBackgroundEnabled,
            preferences.DynamicWallpaper);
        return JsonMcpTool.Result(payload, GuiMcpSettingsJsonContext.Default.McpLauncherSettings);
    }

    private async ValueTask<CallToolResult> SetLauncherSettingsAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        if (arguments is not { Count: > 0 })
            return JsonMcpTool.Error("invalid_arguments", "Provide at least one launcher setting.");

        var patch = new SettingsMcpTools.LauncherPatch();
        bool? devMode = null;

        foreach (var (key, value) in arguments)
        {
            if (patch.TryRead(key, value, localization)) continue;
            switch (key)
            {
                case "language" when ReadString(value, 32) is not null:
                    return JsonMcpTool.Error("invalid_arguments", "Use a language tag from get_launcher_settings.");
                case "dev_mode" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    devMode = value.GetBoolean();
                    break;
                default:
                    return SettingsMcpTools.InvalidSetting(key);
            }
        }

        if ((patch.Publisher is not null || patch.AuditMode is not null || devMode is not null) &&
            (dialogs.HasPendingConfirmation || dialogs.CurrentRequest is not (null or DialogRequest.LauncherSettings)))
            return JsonMcpTool.Error("busy", "Close the active launcher dialog before changing publisher or mode.");

        var applied = await shared.UpdateLauncherAsync(patch, token,
            current => current with { DevMode = devMode ?? current.DevMode });
        return applied
            ? ReadLauncherSettings()
            : JsonMcpTool.Error("audit_mode_required", "Set audit_mode to true to change publisher.");
    }

    private CallToolResult GetGameSettings(IReadOnlyDictionary<string, JsonElement>? arguments) =>
        shared.TryResolveGameForRead(arguments, out var appCode, out var error)
            ? ReadGameSettings(appCode)
            : error!;

    private async ValueTask<CallToolResult> SetGameSettingsAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        if (arguments is not { Count: > 1 } || !arguments.TryGetValue("app_code", out var code) ||
            ReadString(code, 64) is not { } id)
            return JsonMcpTool.Error("invalid_arguments", "Provide app_code and at least one game setting.");
        if (catalog.Find(id) is not { } game) return SettingsMcpTools.UnknownGame();

        var patch = new SettingsMcpTools.GamePatch();
        bool? injectionEnabled = null;
        InjectionMethod? injectionMethod = null;
        List<string>? addDllPaths = null;
        HashSet<string>? removeDllIds = null;
        foreach (var (key, value) in arguments)
        {
            if (patch.TryRead(key, value)) continue;
            switch (key)
            {
                case "app_code":
                    break;
                case "injection_enabled" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    injectionEnabled = value.GetBoolean();
                    break;
                case "injection_method" when ReadString(value, 32) is "remote_thread" or "thread_context":
                    injectionMethod = value.GetString() == "thread_context"
                        ? InjectionMethod.ThreadContext
                        : InjectionMethod.RemoteThread;
                    break;
                case "add_injection_dll_paths" when ReadDllPaths(value) is { } paths:
                    addDllPaths = paths;
                    break;
                case "remove_injection_dll_ids" when ReadOpaqueDllIds(value) is { } ids:
                    removeDllIds = ids;
                    break;
                default:
                    return SettingsMcpTools.InvalidSetting(key);
            }
        }

        if (!patch.IsSupported(game.AppCode))
            return JsonMcpTool.Error("unsupported", "This game does not support one or more requested settings.");
        var mutatesInjection = injectionEnabled is not null || injectionMethod is not null ||
                               addDllPaths is not null || removeDllIds is not null;
        if (mutatesInjection && !DevelopmentAvailable) return DevelopmentRequired();
        if (addDllPaths is not null && addDllPaths.Any(static path => !File.Exists(path)))
            return JsonMcpTool.Error("not_found", "One or more DLL files do not exist.");

        var developmentDenied = false;
        var missingDllId = false;
        var tooManyDlls = false;
        await settings.UpdateGameAsync(game.AppCode, current =>
        {
            // 在设置写入回调内复核开发模式门禁与已存条目，任一条件不满足时放弃整次补丁。
            if (mutatesInjection && !DevelopmentAvailable)
            {
                developmentDenied = true;
                return current;
            }

            var injection = current.Injection;
            if (removeDllIds is not null || addDllPaths is not null)
            {
                var storedPaths = injection?.DllPaths ?? [];
                List<string> updatedPaths = [];
                if (removeDllIds is not null)
                {
                    HashSet<string> matched = [with(StringComparer.Ordinal)];
                    foreach (var path in storedPaths)
                    {
                        var entryId = InjectionDllId(game.AppCode, path);
                        if (removeDllIds.Contains(entryId))
                            matched.Add(entryId);
                        else
                            updatedPaths.Add(path);
                    }

                    if (matched.Count != removeDllIds.Count)
                    {
                        missingDllId = true;
                        return current;
                    }
                }
                else
                {
                    updatedPaths.AddRange(storedPaths);
                }

                if (addDllPaths is not null)
                {
                    // 保留既有条目原始字符串与顺序，按规范化路径大小写不敏感去重后追加新 DLL。
                    HashSet<string> existing = [with(StringComparer.OrdinalIgnoreCase)];
                    foreach (var path in updatedPaths)
                        existing.Add(NormalizeDllPath(path) ?? path);

                    foreach (var path in addDllPaths)
                    {
                        if (existing.Add(path))
                            updatedPaths.Add(path);
                    }

                    if (updatedPaths.Count > MaxInjectionDllItems)
                    {
                        tooManyDlls = true;
                        return current;
                    }
                }

                injection = (injection ?? new()) with { DllPaths = [.. updatedPaths] };
            }

            if (injectionEnabled is { } enabled)
                injection = (injection ?? new()) with { Enabled = enabled };
            if (injectionMethod is { } method)
                injection = (injection ?? new()) with { Method = method };

            return patch.Apply(current) with { Injection = injection };
        }, token);
        if (developmentDenied) return DevelopmentRequired();
        if (missingDllId)
            return JsonMcpTool.Error("not_found", "One or more injection DLL IDs were not found in the current game settings. Call get_game_settings to refresh.");
        if (tooManyDlls)
            return JsonMcpTool.Error("invalid_arguments", $"At most {MaxInjectionDllItems} injection DLL entries can be configured per game.");
        return ReadGameSettings(game.AppCode);
    }

    private CallToolResult ReadGameSettings(string appCode)
    {
        var current = settings.GetGame(appCode);
        var preferences = SettingsMcpTools.ReadGame(current);
        var showDev = DevelopmentAvailable;
        // 仅在开发设置可见时投影注入方式、文件名与稳定不透明 ID，不暴露完整路径也不访问磁盘上的 DLL。
        var injectionMethod = showDev
            ? current.Injection?.Method == InjectionMethod.ThreadContext ? "thread_context" : "remote_thread"
            : null;
        McpInjectionDll[]? injectionDlls = showDev
            ? [.. (current.Injection?.DllPaths ?? []).Select(path =>
                new McpInjectionDll(InjectionDllId(appCode, path), Path.GetFileName(path ?? "")))]
            : null;
        var payload = new McpGameSettings(
            appCode,
            preferences.SupportsRenderMode,
            preferences.RenderMode,
            preferences.SupportsDeepProfiler,
            preferences.DeepProfiler,
            preferences.DeepProfilerLaunchCount,
            preferences.LaunchArguments,
            showDev ? current.Injection?.Enabled == true : null,
            injectionMethod,
            injectionDlls);
        return JsonMcpTool.Result(payload, GuiMcpSettingsJsonContext.Default.McpGameSettings);
    }

    private CallToolResult OpenGameSettings(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        var game = selection.CurrentGame;
        var page = GameSettingsPage.Management;
        if (arguments is not null)
        {
            foreach (var (key, value) in arguments)
            {
                switch (key)
                {
                    case "app_code" when ReadString(value, 64) is { } appCode:
                        game = catalog.Find(appCode);
                        break;
                    case "page" when ReadString(value, 16) is "management" or "advanced" or "logs" or "development":
                        page = value.GetString() switch
                        {
                            "advanced" => GameSettingsPage.Advanced,
                            "logs" => GameSettingsPage.Logs,
                            "development" => GameSettingsPage.Development,
                            _ => GameSettingsPage.Management,
                        };
                        break;
                    default:
                        return SettingsMcpTools.InvalidSetting(key);
                }
            }
        }

        if (game is null) return SettingsMcpTools.UnknownGame();
        if (page == GameSettingsPage.Development && !DevelopmentAvailable) return DevelopmentRequired();
        if (page == GameSettingsPage.Logs && KnownGames.ByIdentifier(game.AppCode)?.SupportsDeepProfiler != true)
            return JsonMcpTool.Error("unsupported", "The logs page is unavailable for this game.");

        var request = new DialogRequest.GameSettings(game.AppCode, page);
        if (dialogs.HasPendingConfirmation || dialogs.CurrentRequest is { } current && current != request)
            return JsonMcpTool.Error("busy", "Close the active launcher dialog before opening game settings.");
        if (GuiMcpOperations.GetWindow() is not { } window)
            return JsonMcpTool.Error("unavailable", "The launcher window is unavailable.");

        window.ShowAndActivate();
        if (dialogs.CurrentRequest is null) dialogs.Show(request);
        return JsonMcpTool.Result(new McpOperationResult("ok"));
    }

    private bool DevelopmentAvailable => settings.Launcher is { AuditMode: true, DevMode: true };

    private static CallToolResult DevelopmentRequired() =>
        JsonMcpTool.Error("development_mode_required", "Enable both audit_mode and dev_mode in launcher settings.");

    private static string? ReadString(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text &&
        text.Length <= maxLength && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) ? text : null;

    private static List<string>? ReadDllPaths(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return null;
        var length = value.GetArrayLength();
        if (length is 0 or > MaxInjectionDllItems) return null;

        List<string> paths = [with(length)];
        foreach (var item in value.EnumerateArray())
        {
            if (ReadString(item, MaxDllPathLength) is not { } raw ||
                NormalizeDllPath(raw) is not { } fullPath)
                return null;
            paths.Add(fullPath);
        }

        return paths;
    }

    // 仅接受本地盘符绝对 .dll 路径，拒绝相对路径与 UNC/设备路径。
    private static string? NormalizeDllPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed)) return null;

        string full;
        try { full = Path.GetFullPath(trimmed); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (full.Length < 5 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' ||
            full.AsSpan(2).IndexOf(':') >= 0)
            return null;
        return Path.GetExtension(full.AsSpan()).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static HashSet<string>? ReadOpaqueDllIds(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0) return null;

        HashSet<string> ids = [with(StringComparer.Ordinal)];
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { } id ||
                !IsOpaqueDllId(id))
                return null;
            ids.Add(id);
        }

        return ids;
    }

    private static bool IsOpaqueDllId(string value) =>
        value.Length == SHA256.HashSizeInBytes * 2 && !value.AsSpan().ContainsAnyExcept(LowerHexChars);

    // 以不可出现在游戏标识与 Windows 路径中的 NUL 作为分隔符，避免字段边界碰撞。
    private static string InjectionDllId(string appCode, string? storedPath)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{appCode}\0{storedPath}"), hash);
        return Convert.ToHexStringLower(hash);
    }
}

internal sealed record McpLauncherSettings(
    string Language,
    string[] AvailableLanguages,
    string Publisher,
    bool AuditMode,
    bool DevMode,
    int MaxParallelDownloads,
    long DownloadSpeedLimitKib,
    bool CloseToTray,
    bool ImmersionMode,
    bool ReduceMotion,
    bool DynamicBackgroundEnabled,
    bool DynamicWallpaper);

internal sealed record McpInjectionDll(string Id, string Name);

internal sealed record McpGameSettings(
    string AppCode,
    bool SupportsRenderMode,
    string? RenderMode,
    bool SupportsDeepProfiler,
    bool? DeepProfiler,
    int? DeepProfilerLaunchCount,
    string? LaunchArguments,
    bool? InjectionEnabled,
    string? InjectionMethod,
    McpInjectionDll[]? InjectionDlls);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpLauncherSettings))]
[JsonSerializable(typeof(McpGameSettings))]
[JsonSerializable(typeof(McpInjectionDll))]
internal sealed partial class GuiMcpSettingsJsonContext : JsonSerializerContext;
