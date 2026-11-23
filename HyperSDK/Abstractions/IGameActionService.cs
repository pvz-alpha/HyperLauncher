using HyperSDK.Models;
using HyperSDK.Install;
using HyperSDK.Games;

namespace HyperSDK.Abstractions;

/// <summary>编排安装、更新、校验、修复、启动和卸载等主要游戏操作。</summary>
public interface IGameActionService
{

    /// <summary>主按钮展示状态变化流。</summary>
    IObservable<MainButtonPresentation> Presentation { get; }

    /// <summary>当前主要游戏操作的进度流。</summary>
    IObservable<DownloadState?> Progress { get; }

    bool CanStartIntegrityCheck(string appCode);

    /// <summary>校验指定游戏并修复缺失或损坏的文件。</summary>
    Task<bool> StartIntegrityCheckAsync(string appCode, CancellationToken cancellationToken = default);

    /// <summary>根据当前主按钮状态执行默认操作。</summary>
    Task InvokeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 主按钮将要执行“更新游戏”时返回更新确认框的空间与补丁估算；不是更新、正在续传或无法取得版本信息时返回 null，
    /// 调用方此时不弹确认框，直接调用 <see cref="InvokeAsync"/>。
    /// </summary>
    Task<UpdateEstimate?> EstimateUpdateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<UpdateEstimate?>(null);

    /// <summary>只在指定游戏仍等待正式更新时启动该更新。</summary>
    Task<bool> StartUpdateAsync(
        string appCode, string? confirmedTargetVersion = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>暂停当前可暂停操作。</summary>
    Task PauseAsync(CancellationToken cancellationToken = default);
    /// <summary>恢复当前已暂停或可续传操作。</summary>
    Task ResumeAsync(CancellationToken cancellationToken = default);

    /// <summary>取消当前操作并保留可续传数据。</summary>
    Task CancelAsync(CancellationToken cancellationToken = default);

    /// <summary>卸载指定游戏。</summary>
    Task UninstallAsync(string appCode, CancellationToken cancellationToken = default);
}

/// <summary>发现、下载和维护新版本预下载缓存。</summary>
public interface IPreDownloadService
{
    /// <summary>预下载按钮展示状态变化流。</summary>
    IObservable<PreDownloadPresentation> Presentation { get; }
    /// <summary>当前预下载任务的进度流。</summary>
    IObservable<DownloadState?> Progress { get; }

    /// <summary>重新检测指定游戏是否提供预下载。</summary>
    Task RefreshAsync(string? appCode = null, CancellationToken cancellationToken = default);
    /// <summary>根据当前预下载按钮状态开始、暂停或恢复任务。</summary>
    Task InvokeAsync(CancellationToken cancellationToken = default);
    /// <summary>暂停当前预下载任务。</summary>
    Task PauseAsync(CancellationToken cancellationToken = default);
    /// <summary>取消当前预下载任务并保留可续传数据。</summary>
    Task CancelAsync(CancellationToken cancellationToken = default);
}

/// <summary>校验游戏文件并修复缺失或损坏内容。</summary>
public interface IIntegrityService
{

    /// <summary>校验指定游戏并生成完整性报告。</summary>
    Task<IntegrityReport> VerifyAsync(
        string appCode,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>按照既有完整性报告修复指定游戏。</summary>
    Task RepairAsync(
        string appCode,
        IntegrityReport report,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default,
        IFileDownloader? downloader = null);
}

public sealed record IntegrityReport
{
    /// <summary>该完整性报告所属游戏的 appcode。</summary>
    public string AppCode { get; init; } = "";
    public int FilesChecked { get; init; }

    public IReadOnlyList<string> Corrupt { get; init; } = [];

    public IReadOnlyList<string> Missing { get; init; } = [];

    public long RepairSize { get; init; }

    public bool IsHealthy => Corrupt.Count == 0 && Missing.Count == 0;

    internal InstalledGame? CheckedInstallation { get; init; }
    internal GameConfigIni? CheckedConfig { get; init; }
    internal GameManifest? CheckedManifest { get; init; }
}

/// <summary>统计和清理安装、更新及预下载产生的暂存数据。</summary>
public interface IDownloadCacheService
{

    /// <summary>统计全部受管下载缓存的字节数。</summary>
    Task<long> MeasureAsync(CancellationToken cancellationToken = default);

    Task<long> MeasureGameAsync(string appCode, CancellationToken cancellationToken = default) =>
        MeasureAsync(cancellationToken);

    /// <summary>停止缓存所有者并清理受管下载缓存，返回释放的字节数。</summary>
    Task<long> ClearAsync(CancellationToken cancellationToken = default);

    Task<long> ClearGameAsync(string appCode, CancellationToken cancellationToken = default) =>
        ClearAsync(cancellationToken);
}
