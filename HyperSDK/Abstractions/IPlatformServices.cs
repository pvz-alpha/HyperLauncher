using HyperSDK.Models;

namespace HyperSDK.Abstractions;

/// <summary>启动游戏进程并跟踪其运行状态。</summary>
public interface IGameProcessLauncher
{

    /// <summary>当前正在运行的游戏 appcode 集合变化流。</summary>
    IObservable<IReadOnlySet<string>> Running { get; }

    /// <summary>判断指定游戏是否正在运行。</summary>
    bool IsRunning(string appCode);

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

/// <summary>创建和检查桌面游戏快捷方式。</summary>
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
