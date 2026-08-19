using HyperSDK.Install;
using HyperSDK.Orchestration;

namespace HyperSDK.Abstractions;

public interface IChannelSwitchService
{
    IObservable<ChannelSwitchProgress?> Progress { get; }

    Task<IReadOnlyList<GameChannel>> GetAvailableChannelsAsync(
        string uuid, CancellationToken cancellationToken = default);

    Task<GameChannel?> GetCurrentAsync(string uuid, CancellationToken cancellationToken = default);

    Task<ChannelSwitchPlan> PlanAsync(
        string uuid,
        GameChannel target,
        CancellationToken cancellationToken = default);

    Task<InstallResult> SwitchAsync(
        ChannelSwitchPlan plan,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task PauseAsync(string uuid, CancellationToken cancellationToken = default);

    Task ResumeAsync(string uuid, CancellationToken cancellationToken = default);

    Task CancelAsync(string uuid, CancellationToken cancellationToken = default);
}
