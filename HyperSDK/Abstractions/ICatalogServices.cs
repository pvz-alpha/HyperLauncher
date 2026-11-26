using HyperSDK.Models;

namespace HyperSDK.Abstractions;

/// <summary>提供启动器支持的游戏目录及其实时状态。</summary>
public interface IGameCatalogService
{

    /// <summary>游戏目录变化流。</summary>
    IObservable<IReadOnlyList<Game>> Games { get; }

    /// <summary>获取当前游戏目录快照。</summary>
    IReadOnlyList<Game> Current { get; }

    /// <summary>刷新游戏目录来源。</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>按跨渠道稳定的 appcode 查找游戏。</summary>
    Game? Find(string appCode);
}

/// <summary>发现、登记并维护本机已安装游戏。</summary>
public interface IGameRegistry
{
    /// <summary>已安装游戏变化流。</summary>
    IObservable<IReadOnlyList<InstalledGame>> Installed { get; }

    /// <summary>获取当前已安装游戏快照。</summary>
    IReadOnlyList<InstalledGame> Current { get; }

    /// <summary>按跨渠道稳定的 appcode 查找当前选中的已安装游戏。</summary>
    InstalledGame? Find(string appCode);

    /// <summary>获取同一 appcode 下探测到的全部渠道安装。</summary>
    IReadOnlyList<InstalledGame> FindAll(string appCode) =>
        Find(appCode) is { } game ? [game] : [];

    /// <summary>将指定渠道安装设为当前启动目标。</summary>
    Task<bool> SelectInstallationAsync(string appCode, string channelId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>重新扫描本机游戏安装。</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>登记或更新一个游戏安装。</summary>
    Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default);

    /// <summary>移除指定游戏的安装登记。</summary>
    Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default);
}

public sealed record InstalledGame
{
    /// <summary>跨渠道稳定的官方游戏标识。</summary>
    public string AppCode { get; init; } = "";

    public string InstallPath { get; init; } = "";

    public string? Version { get; init; }

    public string? ExecutablePath { get; init; }

    public long SizeOnDisk { get; init; }

    public DateTimeOffset? InstalledAt { get; init; }

    public bool NeedsRepair { get; init; }

    /// <summary>同一 appcode 下的全部安装；当前记录自身是按选择规则确定的活动安装。</summary>
    public IReadOnlyList<GameInstallation> Installations { get; init; } = [];

    public string? ChannelId { get; init; }

    public string? Channel { get; init; }

    public string? SubChannel { get; init; }

    /// <summary>扫描得到的容量可变化，路径、版本和渠道共同标识同一次操作的目标。</summary>
    public bool HasSameIdentity(InstalledGame other) =>
        string.Equals(AppCode, other.AppCode, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(InstallPath, other.InstallPath, StringComparison.OrdinalIgnoreCase) &&
        Version == other.Version && Channel == other.Channel && SubChannel == other.SubChannel;
}

public sealed record GameInstallation
{
    /// <summary>跨渠道稳定的官方游戏标识。</summary>
    public string AppCode { get; init; } = "";

    public string InstallPath { get; init; } = "";

    public string? Version { get; init; }

    public string? ExecutablePath { get; init; }

    public long SizeOnDisk { get; init; }

    public DateTimeOffset? InstalledAt { get; init; }

    public bool NeedsRepair { get; init; }

    public string? ChannelId { get; init; }

    public string? Channel { get; init; }

    public string? SubChannel { get; init; }
}

/// <summary>维护当前游戏选择和用户定义的游戏顺序。</summary>
public interface IGameSelectionService
{

    /// <summary>当前游戏变化流。</summary>
    IObservable<Game?> Current { get; }

    /// <summary>获取当前选择的游戏。</summary>
    Game? CurrentGame { get; }

    /// <summary>切换到指定 appcode 的游戏。</summary>
    Task SelectAsync(string appCode, CancellationToken cancellationToken = default);

    /// <summary>持久化游戏 appcode 的显示顺序。</summary>
    Task ReorderAsync(IReadOnlyList<string> appCodesInOrder, CancellationToken cancellationToken = default);
}
