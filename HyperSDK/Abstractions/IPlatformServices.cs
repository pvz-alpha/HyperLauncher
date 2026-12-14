using HyperSDK.Models;

namespace HyperSDK.Abstractions;

/// <summary>启动游戏进程并跟踪其运行状态。</summary>
public interface IGameProcessLauncher
{

    /// <summary>当前正在运行的游戏 appcode 集合变化流。</summary>
    IObservable<IReadOnlySet<string>> Running { get; }

    /// <summary>判断指定游戏是否正在运行。</summary>
    bool IsRunning(string appCode);

    /// <summary>获取正在运行的指定游戏进程 ID。</summary>
    bool TryGetProcessId(string appCode, out int processId)
    {
        processId = 0;
        return false;
    }

    Task ReattachAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task ScanInstalledProcessesAsync(
        IReadOnlyList<InstalledGame> installations, CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task<bool> CloseTrackedGameAsync(string appCode, CancellationToken cancellationToken = default) =>
        Task.FromResult(!IsRunning(appCode));

    /// <summary>按安装信息和启动设置启动游戏。</summary>
    Task<GameLaunchResult> LaunchAsync(
        InstalledGame game,
        GameSettings settings,
        CancellationToken cancellationToken = default);

    /// <summary>游戏进程退出事件流。</summary>
    IObservable<string> Exited { get; }
}

public sealed record GameLaunchResult
{
    public bool Started { get; init; }
    public int? ProcessId { get; init; }

    public string? CommandLine { get; init; }

    public string? Error { get; init; }

    public bool IsBlockedByLowDiskSpace { get; init; }
}

/// <summary>创建、检查和刷新启动器拥有的桌面游戏快捷方式。</summary>
public interface IShortcutService
{
    /// <summary>创建或更新桌面快捷方式。</summary>
    Task<bool> CreateDesktopShortcutAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default);

    /// <summary>判断指定名称的桌面快捷方式是否存在。</summary>
    bool DesktopShortcutExists(string name);

    /// <summary>刷新属于本启动器的桌面、开始菜单与任务栏快捷方式图标，必要时补写非桌面快捷方式 AUMID。</summary>
    Task<ShortcutIconRefreshResult> RefreshOwnedGameShortcutIconsAsync(
        string launcherExecutablePath,
        IReadOnlyDictionary<string, string> iconPathsByAppCode,
        IReadOnlyList<string>? searchDirectories = null,
        CancellationToken cancellationToken = default,
        string? appIconPath = null,
        string? appUserModelId = null) =>
        Task.FromResult(new ShortcutIconRefreshResult(0, 0, 0));

    /// <summary>启动时检查并修复固定在任务栏的本启动器快捷方式（目标、工作目录、缺失图标与空 AUMID）。</summary>
    Task<ShortcutIconRefreshResult> RepairPinnedTaskbarShortcutsAsync(
        string launcherExecutablePath,
        string? appIconPath = null,
        string? appUserModelId = null,
        IReadOnlyList<string>? taskbarDirectories = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ShortcutIconRefreshResult(0, 0, 0));
}

public readonly record struct ShortcutIconRefreshResult(int Matched, int Updated, int Failed);

/// <summary>查询并缓存原生 get_game_icon 的 ICO 图标，独立于 Web 左栏的 web_icon。</summary>
public interface INativeGameIconService
{
    /// <summary>原生游戏图标缓存发生变化时的通知流。</summary>
    IObservable<bool> IconsUpdated { get; }

    /// <summary>应用图标路径发生变化时的通知流（仅合作单游戏分发渠道触发）。</summary>
    IObservable<string?> AppIconUpdated { get; }

    /// <summary>向原生 /api/proxy/batch_proxy 查询 get_game_icon 并同步本地校验后的 ICO 缓存。</summary>
    Task<bool> RefreshAsync(
        IReadOnlyDictionary<string, string>? fallbackIconPaths = null,
        CancellationToken cancellationToken = default);

    /// <summary>解析游戏当前有效的本地 ICO 路径；若无可用远程缓存则返回回退路径。</summary>
    string? GetEffectiveGameIconPath(string appCode, string? fallbackPath = null, LauncherRegion? publisher = null);

    /// <summary>按官方渠道规则返回应用窗口/托盘/任务栏图标路径；官服多游戏分发始终返回 null 以保留默认应用图标。</summary>
    string? GetEffectiveAppIconPath(string? primaryGameFallbackPath = null);
}

/// <summary>向指定的已启动游戏进程加载用户明确选择的 DLL。</summary>
public interface IGameInjectionService
{
    /// <summary>按配置顺序注入 DLL；全部成功或没有启用配置时返回成功。</summary>
    GameInjectionResult Inject(int processId, GameInjectionSettings settings);
}

public sealed record GameInjectionResult
{
    public bool Succeeded { get; init; }

    public int InjectedCount { get; init; }

    public int? FailedIndex { get; init; }

    public int? Win32Error { get; init; }

    public string? Error { get; init; }

    public static GameInjectionResult Success(int count) => new()
    {
        Succeeded = true,
        InjectedCount = count,
    };
}

/// <summary>检测处理器微代码并提供兼容性公告入口。</summary>
public interface IMicrocodeService
{

    /// <summary>检测当前设备的微代码状态。</summary>
    Task<MicrocodeInfo?> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>获取微代码问题说明地址。</summary>
    Uri AdvisoryUri { get; }
}

/// <summary>读取启动器诊断所需的硬件和系统信息。</summary>
public interface IHardwareInfo
{
    /// <summary>读取当前硬件信息快照。</summary>
    Task<HardwareSnapshot> GetAsync(CancellationToken cancellationToken = default);
}

public sealed record HardwareSnapshot
{
    public string? CpuName { get; init; }
    public string? BaseboardName { get; init; }
    public string? BiosVersion { get; init; }
    public string? BiosReleaseDate { get; init; }
    public string? MicrocodeVersion { get; init; }
    public long TotalPhysicalMemory { get; init; }
    public string? GpuName { get; init; }
    public string? OsVersion { get; init; }
}

/// <summary>协调单实例门禁和第二实例激活请求。</summary>
public interface ISingleInstanceGuard : IDisposable
{

    /// <summary>获取当前进程是否为主实例。</summary>
    bool IsPrimary { get; }

    /// <summary>第二实例传入的激活命令流。</summary>
    IObservable<string> ActivationRequested { get; }

    /// <summary>向已运行的主实例发送激活命令。</summary>
    Task SignalPrimaryAsync(string commandLine, CancellationToken cancellationToken = default);
}

/// <summary>记录结构化事件和诊断日志。</summary>
public interface ITelemetry
{
    /// <summary>记录一个结构化事件。</summary>
    void Event(string name, IReadOnlyDictionary<string, string>? properties = null);
    /// <summary>记录指定级别的诊断消息。</summary>
    void Log(TelemetryLevel level, string message, Exception? exception = null);
}

public enum TelemetryLevel
{
    Debug,
    Info,
    Warning,
    Error,
}


/// <summary>单进程内采集的图形适配器信息（对照官方 GamesPerf CPerfGPUMgr 输出）。</summary>
public sealed record PerfGpuAdapter
{
    public string Name { get; init; } = "";
    public uint VendorId { get; init; }
    public uint DeviceId { get; init; }
    public ulong DedicatedVideoMemoryBytes { get; init; }
    public ulong SharedSystemMemoryBytes { get; init; }
    public bool IsDiscrete { get; init; }
    public bool IsDefault { get; init; }
    public bool IsPrimaryDisplay { get; init; }
    public bool IsHighPerformance { get; init; }
}

/// <summary>单进程内采集的硬件概要（供动态壁纸自动降级判定使用）。</summary>
public sealed record PerfHardwareProfile
{
    public string CpuName { get; init; } = "";
    public uint CpuClockMhz { get; init; }
    public IReadOnlyList<PerfGpuAdapter> Gpus { get; init; } = [];
    public ulong TotalMemoryMb { get; init; }
}

/// <summary>动态壁纸自动降级评估结果（对照官方 STVideoDegradationPolicyResult）。</summary>
public sealed record VideoDegradationResult
{
    public bool Ready { get; init; }
    public bool ShouldDegrade { get; init; }
    public string State { get; init; } = "";
    public string Trigger { get; init; } = "";
    public string CpuName { get; init; } = "";
    public string GpuName { get; init; } = "";
    public bool SettingsUpdated { get; init; }
    public bool FallbackTriggered { get; init; }
}

/// <summary>管理远端动态壁纸降级策略拉取、本地缓存、硬件匹配及自动降级应用。</summary>
public interface IVideoDegradationPolicyService
{
    /// <summary>本会话中是否已因资源不足自动触发静态背景降级。</summary>
    bool FallbackTriggered { get; }

    /// <summary>最近一次评估结果。</summary>
    VideoDegradationResult? LastResult { get; }

    /// <summary>自动降级结果就绪或发生变化时推送通知。</summary>
    IObservable<VideoDegradationResult> Evaluated { get; }

    /// <summary>采集硬件、读取缓存并拉取最新策略，若当前处于 Default 状态则完成一次自动降级判定与应用。</summary>
    Task<VideoDegradationResult> EvaluateAsync(CancellationToken cancellationToken = default);
}

/// <summary>单进程内轻量性能采样报告（对照官方 GamesPerf MonitorReport）。</summary>
public sealed record ProcessPerformanceReport
{
    public string AppCode { get; init; } = "";
    public int ProcessId { get; init; }
    public bool IsGameProcess { get; init; }
    public bool IsAlive { get; init; }
    public double CpuPercent { get; init; }
    public ulong WorkingSetBytes { get; init; }
    public ulong PrivateBytes { get; init; }
    public ulong IoReadBytesPerSec { get; init; }
    public ulong IoWriteBytesPerSec { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
}

/// <summary>在单进程内周期性采样启动器与已启动游戏进程的资源占用并上报遥测（替代独立 GamesPerf.exe）。</summary>
public interface IProcessPerformanceMonitor : IDisposable
{
    /// <summary>最近一次采样报告流。</summary>
    IObservable<ProcessPerformanceReport> Reports { get; }

    /// <summary>开始监控当前启动器进程自身。</summary>
    void StartLauncherMonitor(string launcherAppCode);

    /// <summary>开始或替换监控指定游戏进程（同一时间至多一个游戏监控槽位，与官方 CPerfMgr 对齐）。</summary>
    void TrackGameProcess(string appCode, int processId);

    /// <summary>停止游戏进程监控槽位。</summary>
    void StopGameProcess(string? appCode = null);
}
