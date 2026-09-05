using HyperSDK.Install;
using HyperSDK.Orchestration;

namespace HyperSDK.Abstractions;

/// <summary>规划并执行游戏渠道文件切换。</summary>
public interface IChannelSwitchService
{
    /// <summary>当前渠道切换进度流。</summary>
    IObservable<ChannelSwitchProgress?> Progress { get; }

    /// <summary>获取指定游戏支持的目标渠道。</summary>
    Task<IReadOnlyList<GameChannel>> GetAvailableChannelsAsync(
        string appCode, CancellationToken cancellationToken = default);

    /// <summary>读取指定游戏安装当前所属渠道。</summary>
    Task<GameChannel?> GetCurrentAsync(string appCode, CancellationToken cancellationToken = default);

    /// <summary>计算切换到目标渠道所需的文件差异。</summary>
    Task<ChannelSwitchPlan> PlanAsync(
        string appCode,
        GameChannel target,
        CancellationToken cancellationToken = default);

    /// <summary>执行已确认的渠道切换计划。</summary>
    Task<InstallResult> SwitchAsync(
        ChannelSwitchPlan plan,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>暂停指定游戏的渠道切换下载。</summary>
    Task PauseAsync(string appCode, CancellationToken cancellationToken = default);

    /// <summary>恢复指定游戏的渠道切换。</summary>
    Task ResumeAsync(string appCode, CancellationToken cancellationToken = default);

    /// <summary>取消指定游戏的渠道切换。</summary>
    Task CancelAsync(string appCode, CancellationToken cancellationToken = default);
}
