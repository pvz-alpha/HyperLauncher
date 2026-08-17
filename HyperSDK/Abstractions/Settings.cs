using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public sealed record LauncherSettings
{

    public string Language { get; init; } = "zh-CN";

    public string? InstallRoot { get; init; }

    public string? LastGameUuid { get; init; }

    public IReadOnlyList<string> GameOrder { get; init; } = [];

    public int MaxParallelDownloads { get; init; } = 8;

    public long DownloadSpeedLimit { get; init; }

    public bool CloseToTray { get; init; }
    public bool RunAtLogin { get; init; }
    public bool AutoUpdateLauncher { get; init; } = true;

    public bool ImmersionMode { get; init; }

    public bool DynamicWallpaper { get; init; } = true;

    public bool ReduceMotion { get; init; }

    public WindowPlacement? Window { get; init; }

    [JsonPropertyName("microcode_notice_ack")] public bool MicrocodeNoticeAcknowledged { get; init; }
}

public sealed record WindowPlacement
{
    public int X { get; init; }
    public int Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public bool Maximized { get; init; }
}

public sealed record GameSettings
{
    public string Uuid { get; init; } = "";

    public string? InstallPath { get; init; }

    public string? InstalledVersion { get; init; }

    public bool AutoUpdate { get; init; }

    public RenderMode RenderMode { get; init; } = RenderMode.Vulkan;

    public string? LaunchArguments { get; init; }

    public string? ServerId { get; init; }

    public bool AutoPreDownload { get; init; }

    public bool DeepProfiler { get; init; }
}
