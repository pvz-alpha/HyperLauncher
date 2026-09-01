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

    /// <summary>按 UUID 查找游戏。</summary>
    Game? Find(string uuid);
}

/// <summary>发现、登记并维护本机已安装游戏。</summary>
public interface IGameRegistry
{
    /// <summary>已安装游戏变化流。</summary>
    IObservable<IReadOnlyList<InstalledGame>> Installed { get; }

    /// <summary>获取当前已安装游戏快照。</summary>
    IReadOnlyList<InstalledGame> Current { get; }

    /// <summary>按 UUID 查找已安装游戏。</summary>
    InstalledGame? Find(string uuid);

    /// <summary>重新扫描本机游戏安装。</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>登记或更新一个游戏安装。</summary>
    Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default);

    /// <summary>移除指定游戏的安装登记。</summary>
    Task UnregisterAsync(string uuid, CancellationToken cancellationToken = default);
}

public sealed record InstalledGame
{
    public string Uuid { get; init; } = "";

    public string InstallPath { get; init; } = "";

    public string? Version { get; init; }

    public string? ExecutablePath { get; init; }

    public long SizeOnDisk { get; init; }

    public DateTimeOffset? InstalledAt { get; init; }

    public bool NeedsRepair { get; init; }
}

/// <summary>维护当前游戏选择和用户定义的游戏顺序。</summary>
public interface IGameSelectionService
{

    /// <summary>当前游戏变化流。</summary>
    IObservable<Game?> Current { get; }

    /// <summary>获取当前选择的游戏。</summary>
    Game? CurrentGame { get; }

    /// <summary>切换到指定 UUID 的游戏。</summary>
    Task SelectAsync(string uuid, CancellationToken cancellationToken = default);

    /// <summary>持久化游戏 UUID 的显示顺序。</summary>
    Task ReorderAsync(IReadOnlyList<string> uuidsInOrder, CancellationToken cancellationToken = default);
}
