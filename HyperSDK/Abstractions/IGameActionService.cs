using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public interface IGameActionService
{

    IObservable<MainButtonPresentation> Presentation { get; }

    IObservable<DownloadState?> Progress { get; }

    Task<IntegrityReport?> CheckGameCompleteAsync(
        string? uuid = null,
        CancellationToken cancellationToken = default);

    Task InvokeAsync(CancellationToken cancellationToken = default);

    Task PauseAsync(CancellationToken cancellationToken = default);
    Task ResumeAsync(CancellationToken cancellationToken = default);

    Task CancelAsync(CancellationToken cancellationToken = default);

    Task UninstallAsync(string uuid, CancellationToken cancellationToken = default);
}

public interface IPreDownloadService
{
    IObservable<PreDownloadPresentation> Presentation { get; }
    IObservable<DownloadState?> Progress { get; }

    Task InvokeAsync(CancellationToken cancellationToken = default);
    Task PauseAsync(CancellationToken cancellationToken = default);
    Task CancelAsync(CancellationToken cancellationToken = default);
}

public interface IIntegrityService
{

    Task<IntegrityReport> VerifyAsync(
        string uuid,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default);

    Task RepairAsync(
        string uuid,
        IntegrityReport report,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed record IntegrityReport
{
    public string Uuid { get; init; } = "";
    public int FilesChecked { get; init; }

    public IReadOnlyList<string> Corrupt { get; init; } = [];

    public IReadOnlyList<string> Missing { get; init; } = [];

    public long RepairSize { get; init; }

    public bool IsHealthy => Corrupt.Count == 0 && Missing.Count == 0;
}

public interface IDownloadCacheService
{

    Task<long> MeasureAsync(CancellationToken cancellationToken = default);

    Task<long> ClearAsync(CancellationToken cancellationToken = default);
}
