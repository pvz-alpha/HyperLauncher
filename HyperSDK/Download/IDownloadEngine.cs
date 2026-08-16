using HyperSDK.Models;

namespace HyperSDK.Download;

public interface IDownloadEngine
{

    bool IsRunning { get; }

    long SpeedLimitBytesPerSecond { get; set; }

    Task<DownloadResult> RunAsync(
        DownloadSession session,
        IProgress<DownloadState>? progress = null,
        CancellationToken ct = default);

    void Pause();

    void Cancel(bool deletePartialFiles = false);
}
