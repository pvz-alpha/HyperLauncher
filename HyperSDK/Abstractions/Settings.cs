using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public sealed record LauncherSettings
{

    [JsonPropertyName("language")] public string Language { get; init; } = "zh-CN";

    [JsonPropertyName("install_root")] public string? InstallRoot { get; init; }

    [JsonPropertyName("last_game_uuid")] public string? LastGameUuid { get; init; }

    [JsonPropertyName("game_order")] public IReadOnlyList<string> GameOrder { get; init; } = [];

    [JsonPropertyName("max_parallel_downloads")] public int MaxParallelDownloads { get; init; } = 8;

    [JsonPropertyName("download_speed_limit")] public long DownloadSpeedLimit { get; init; }

    [JsonPropertyName("close_to_tray")] public bool CloseToTray { get; init; }
    [JsonPropertyName("run_at_login")] public bool RunAtLogin { get; init; }
    [JsonPropertyName("auto_update_launcher")] public bool AutoUpdateLauncher { get; init; } = true;

    [JsonPropertyName("immersion_mode")] public bool ImmersionMode { get; init; }

    [JsonPropertyName("dynamic_wallpaper")] public bool DynamicWallpaper { get; init; } = true;

    [JsonPropertyName("reduce_motion")] public bool ReduceMotion { get; init; }

    [JsonPropertyName("window")] public WindowPlacement? Window { get; init; }

    [JsonPropertyName("microcode_notice_ack")] public bool MicrocodeNoticeAcknowledged { get; init; }
}

public sealed record WindowPlacement
{
    [JsonPropertyName("x")] public int X { get; init; }
    [JsonPropertyName("y")] public int Y { get; init; }
    [JsonPropertyName("width")] public double Width { get; init; }
    [JsonPropertyName("height")] public double Height { get; init; }
    [JsonPropertyName("maximized")] public bool Maximized { get; init; }
}

public sealed record GameSettings
{
    [JsonPropertyName("uuid")] public string Uuid { get; init; } = "";

    [JsonPropertyName("install_path")] public string? InstallPath { get; init; }

    [JsonPropertyName("installed_version")] public string? InstalledVersion { get; init; }

    [JsonPropertyName("auto_update")] public bool AutoUpdate { get; init; }

    [JsonPropertyName("render_mode")] public RenderMode RenderMode { get; init; } = RenderMode.Vulkan;

    [JsonPropertyName("launch_arguments")] public string? LaunchArguments { get; init; }

    [JsonPropertyName("server_id")] public string? ServerId { get; init; }

    [JsonPropertyName("auto_pre_download")] public bool AutoPreDownload { get; init; }

    [JsonPropertyName("deep_profiler")] public bool DeepProfiler { get; init; }
}
