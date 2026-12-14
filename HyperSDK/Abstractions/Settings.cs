using System.Collections.Frozen;
using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public sealed record LauncherSettings
{
    public const int DefaultMcpPort = 7999;

    public string Language { get; init; } = "zh-CN";

    public LauncherRegion Publisher { get; init; } = LauncherRegion.China;

    public string? InstallRoot { get; init; }

    public bool CreateDesktopShortcutOnInstall { get; init; } = true;

    public string? LastGameAppCode { get; init; }

    public IReadOnlyList<string> GameOrder { get; init; } = [];

    public IReadOnlyList<GameRoleBinding> GameRoleBindings { get; init; } = [];

    public IReadOnlyDictionary<LauncherRegion, string> AcceptedProtocolVersions { get; init; } =
        FrozenDictionary<LauncherRegion, string>.Empty;

    public int MaxParallelDownloads { get; init; } = 8;

    public long DownloadSpeedLimit { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long LastDownloadSpeedLimit { get; init; }

    [JsonPropertyName("close_to_tray")]
    public bool? CloseToTrayPreference { get; init; }

    [JsonIgnore]
    public bool CloseToTray
    {
        get => CloseToTrayPreference is true;
        init => CloseToTrayPreference = value;
    }

    public bool RunAtLogin { get; init; }

    public bool ImmersionMode { get; init; }

    /// <summary>官方 1.7.3 动态背景三态启动策略：Default(1) 待首次自动评估，Opened(2) 开启，Closed(3) 关闭。</summary>
    [JsonPropertyName("dynamic_bg_startup_state")]
    public DynamicBackgroundStartupState DynamicBackgroundStartupState
    {
        get;
        init => field = value is DynamicBackgroundStartupState.Default
            or DynamicBackgroundStartupState.Opened
            or DynamicBackgroundStartupState.Closed
            ? value
            : DynamicBackgroundStartupState.Default;
    } = DynamicBackgroundStartupState.Default;

    /// <summary>全局动态背景是否生效（Default 与 Opened 均开启，仅 Closed 关闭）；独立于主页壁纸偏好。</summary>
    [JsonIgnore]
    public bool DynamicBackgroundEnabled
    {
        get => DynamicBackgroundStartupState != DynamicBackgroundStartupState.Closed;
        init => DynamicBackgroundStartupState = value
            ? DynamicBackgroundStartupState.Opened
            : DynamicBackgroundStartupState.Closed;
    }

    public bool DynamicWallpaper { get; init; } = true;

    public bool ReduceMotion { get; init; }

    public bool AuditMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool McpEnabled { get; init; }
    public int McpPort { get; init; } = DefaultMcpPort;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? McpToken { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DevMode { get; init; }

    public WindowPlacement? Window { get; init; }

    [JsonPropertyName("microcode_notice_ack")] public bool MicrocodeNoticeAcknowledged { get; init; }
}

public enum DynamicBackgroundStartupState
{
    Default = 1,
    Opened = 2,
    Closed = 3,
}

public sealed record GameRoleBinding(string UserId, string AppCode, string Uid, string? RoleId);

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
    /// <summary>跨渠道稳定的官方游戏 appcode。</summary>
    public string AppCode { get; init; } = "";

    public string? InstallPath { get; init; }

    public string? InstalledVersion { get; init; }

    public bool AutoUpdate { get; init; }

    public RenderMode RenderMode { get; init; } = RenderMode.Vulkan;
    public DateTimeOffset? NvidiaDriverWarningSnoozedUntil { get; init; }
    public DateTimeOffset? GpuDriverWarningSnoozedUntil { get; init; }

    public string? LaunchArguments { get; init; }

    public bool IsBooked { get; init; }

    public string? ServerId { get; init; }

    public bool AutoPreDownload { get; init; }

    public bool DeepProfiler { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DeepProfilerLaunchCount { get; init; }

    public long SurveyLastUpdate { get; init; }

    /// <summary>仅终末地支持：复制游戏目录中的 PlatformProcess.exe 为启动器同目录的 Games.exe 并以其为父进程启动。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseGamesExeLaunch { get; init; }

    /// <summary>当前游戏启动时使用的 DLL 注入配置。</summary>
    public GameInjectionSettings Injection { get; init => field = value ?? new(); } = new();
}

/// <summary>按游戏保存的进程注入设置。默认关闭，空路径不会触发任何注入操作。</summary>
public sealed record GameInjectionSettings
{
    public bool Enabled { get; init; }

    public InjectionMethod Method { get; init; } = InjectionMethod.RemoteThread;

    public IReadOnlyList<string> DllPaths { get; init => field = value ?? []; } = [];
}

/// <summary>启动游戏时执行 DLL 加载的注入策略。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InjectionMethod>))]
public enum InjectionMethod
{
    [JsonStringEnumMemberName("remote_thread")] RemoteThread,
    [JsonStringEnumMemberName("thread_context")] ThreadContext,
}
