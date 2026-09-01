using HyperSDK.Models;

namespace HyperSDK.Download;

/// <summary>执行支持并发、限速、暂停和续传的下载会话。</summary>
public interface IDownloadEngine
{

    /// <summary>获取下载会话是否正在运行。</summary>
    bool IsRunning { get; }

    /// <summary>获取或设置当前引擎的每秒字节限速；零表示不限速。</summary>
    long SpeedLimitBytesPerSecond { get; set; }

    /// <summary>执行下载会话并报告阶段进度。</summary>
    Task<DownloadResult> RunAsync(
        DownloadSession session,
        IProgress<DownloadState>? progress = null,
        CancellationToken ct = default);

    /// <summary>请求暂停当前会话并保留续传数据。</summary>
    void Pause();

    /// <summary>请求取消当前会话，并可选择删除部分文件。</summary>
    void Cancel(bool deletePartialFiles = false);
}
