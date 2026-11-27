using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Mcp;

public sealed class SettingsMcpTools(
    ISettingsService settings, ILocalizationService localization, IGameCatalogService catalog, IGameSelectionService selection)
{
    private const int BytesPerKiB = 1024;

    public IReadOnlyList<McpServerTool> Create(McpToolDispatch? dispatch = null) =>
    [
        CreateTool("get_launcher_settings", "Get the active publisher, language and download settings.",
            JsonMcpTool.EmptyInput, true, (arguments, _) => ValueTask.FromResult(arguments is { Count: > 0 }
                ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.") : LauncherResult()), dispatch),
        CreateTool("set_launcher_settings", "Change launcher settings. Publisher changes require audit mode.",
            JsonMcpTool.ParseSchema("""
                {"type":"object","properties":{
                  "language":{"type":"string","minLength":1,"maxLength":32},
                  "publisher":{"type":"string","enum":["hypergryph","gryphline"]},
                  "max_parallel_downloads":{"type":"integer","minimum":1,"maximum":16},
                  "download_speed_limit_kib":{"type":"integer","anyOf":[{"const":0},{"minimum":100,"maximum":20480}]},
                  "audit_mode":{"type":"boolean"}
                },"minProperties":1,"additionalProperties":false}
                """), false, SetLauncherAsync, dispatch),
        CreateTool("get_game_settings", "Get render mode and troubleshooting settings for the given or currently selected game.",
            JsonMcpTool.ParseSchema("""
                {"type":"object","properties":{"app_code":{"type":"string","minLength":1,"maxLength":64}},"additionalProperties":false}
                """), true, (arguments, _) => ValueTask.FromResult(GetGame(arguments)), dispatch),
        CreateTool("set_game_settings", "Change render mode or troubleshooting settings for a game.",
            JsonMcpTool.ParseSchema("""
                {"type":"object","properties":{
                  "app_code":{"type":"string","minLength":1,"maxLength":64},
                  "render_mode":{"type":"string","enum":["vulkan","directx11"]},
                  "deep_profiler":{"type":"boolean"}
                },"required":["app_code"],"minProperties":2,"additionalProperties":false}
                """), false, SetGameAsync, dispatch),
    ];

    public McpLauncherPreferences ReadLauncher(LauncherSettings current) =>
        new(localization.Language, [.. localization.Available.Select(locale => locale.Tag)], McpPublisher.Name(current.Publisher),
            current.AuditMode, Math.Clamp(current.MaxParallelDownloads, 1, 16),
            Math.Max(0, current.DownloadSpeedLimit / BytesPerKiB));

    public static McpGamePreferences ReadGame(GameSettings current)
    {
        var known = KnownGames.ByIdentifier(current.AppCode);
        var canRender = known?.SupportsRenderMode == true;
        var canProfile = known?.SupportsDeepProfiler == true;
        return new(current.AppCode, canRender, canRender ? current.RenderMode == RenderMode.DirectX11 ? "directx11" : "vulkan" : null,
            canProfile, canProfile ? current.DeepProfiler : null, canProfile ? current.DeepProfilerLaunchCount : null);
    }

    public async Task<bool> UpdateLauncherAsync(LauncherPatch patch, CancellationToken token,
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
            };
            // 界面专用字段与通用字段一并发布，设置订阅方只收到一次完整变更。
            return applyHostSettings?.Invoke(updated) ?? updated;
        }, token);
        if (auditRequired) return false;

        // 写入偏好后同步运行时词条；语言切换仍走宿主正在使用的通知流。
        if (patch.Language is { } language) await localization.SetLanguageAsync(language);
        return true;
    }

    private CallToolResult LauncherResult() =>
        JsonMcpTool.Result(ReadLauncher(settings.Launcher), SettingsMcpJsonContext.Default.McpLauncherPreferences);

    private CallToolResult GameResult(string appCode) =>
        JsonMcpTool.Result(ReadGame(settings.GetGame(appCode)), SettingsMcpJsonContext.Default.McpGamePreferences);

    private async ValueTask<CallToolResult> SetLauncherAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
    {
        if (arguments is not { Count: > 0 })
            return JsonMcpTool.Error("invalid_arguments", "Provide at least one launcher setting.");
        var patch = new LauncherPatch();
        foreach (var (key, value) in arguments)
        {
            if (!patch.TryRead(key, value, localization)) return InvalidSetting(key);
        }

        return await UpdateLauncherAsync(patch, token).ConfigureAwait(false)
            ? LauncherResult() : JsonMcpTool.Error("audit_mode_required", "Set audit_mode to true to change publisher.");
    }

    private CallToolResult GetGame(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null or { Count: 0 })
            return selection.CurrentGame is { } current ? GameResult(current.AppCode) : UnknownGame();
        if (arguments.Count != 1 || !arguments.TryGetValue("app_code", out var code) || GameMcpTools.ReadString(code, 64) is not { } id)
            return InvalidSetting("app_code");
        return catalog.Find(id) is { } game ? GameResult(game.AppCode) : UnknownGame();
    }

    private async ValueTask<CallToolResult> SetGameAsync(
        IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken token)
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

    private static McpServerTool CreateTool(string name, string description, JsonElement input, bool readOnly,
        Func<IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<CallToolResult>> invoke,
        McpToolDispatch? dispatch) => new JsonMcpTool(new Tool
        {
            Name = name, Description = description, InputSchema = input,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = readOnly, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false,
            },
        }, invoke, dispatch);

    private static CallToolResult InvalidSetting(string key) =>
        JsonMcpTool.Error("invalid_arguments", $"Unsupported argument or invalid value for '{key}'. See this tool's input schema.");

    private static CallToolResult UnknownGame() =>
        JsonMcpTool.Error("game_not_found", "Use an app_code from list_games.");

    public sealed class LauncherPatch
    {
        public LauncherRegion? Publisher { get; private set; }
        public bool? AuditMode { get; private set; }
        internal string? Language { get; private set; }
        internal int? Concurrency { get; private set; }
        internal long? SpeedLimit { get; private set; }

        public bool TryRead(string key, JsonElement value, ILocalizationService localization)
        {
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
                case "audit_mode" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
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
        };
    }
}

public sealed record McpLauncherPreferences(string Language, string[] AvailableLanguages, string Publisher,
    bool AuditMode, int MaxParallelDownloads, long DownloadSpeedLimitKib);

public sealed record McpGamePreferences(string AppCode, bool SupportsRenderMode, string? RenderMode,
    bool SupportsDeepProfiler, bool? DeepProfiler, int? DeepProfilerLaunchCount);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpLauncherPreferences))]
[JsonSerializable(typeof(McpGamePreferences))]
internal sealed partial class SettingsMcpJsonContext : JsonSerializerContext;
