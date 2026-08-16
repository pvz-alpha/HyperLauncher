using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public interface IGameProcessLauncher
{

    IObservable<IReadOnlySet<string>> Running { get; }

    bool IsRunning(string uuid);

    Task<GameLaunchResult> LaunchAsync(
        InstalledGame game,
        GameSettings settings,
        CancellationToken cancellationToken = default);

    IObservable<string> Exited { get; }
}

public sealed record GameLaunchResult
{
    public bool Started { get; init; }
    public int? ProcessId { get; init; }

    public string? CommandLine { get; init; }

    public string? Error { get; init; }
}

public interface IShortcutService
{
    Task<bool> CreateDesktopShortcutAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default);

    bool DesktopShortcutExists(string name);
}

public interface IMicrocodeService
{

    Task<MicrocodeInfo?> CheckAsync(CancellationToken cancellationToken = default);

    Uri AdvisoryUri { get; }
}

public interface IHardwareInfo
{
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

public interface ISingleInstanceGuard : IDisposable
{

    bool IsPrimary { get; }

    IObservable<string> ActivationRequested { get; }

    Task SignalPrimaryAsync(string commandLine, CancellationToken cancellationToken = default);
}

public interface ITelemetry
{
    void Event(string name, IReadOnlyDictionary<string, string>? properties = null);
    void Log(TelemetryLevel level, string message, Exception? exception = null);
}

public enum TelemetryLevel
{
    Debug,
    Info,
    Warning,
    Error,
}
