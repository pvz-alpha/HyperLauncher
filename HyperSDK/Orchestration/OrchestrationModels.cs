using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public enum LauncherOperation
{
    None,
    Install,
    Update,
    Repair,
    Verify,
    PreDownload,
    Launch,
    Uninstall,
}

public enum OperationStatus
{
    Idle,
    Queued,
    Running,
    Paused,
    Faulted,
    Completed,
}

public enum ReleaseStanding
{

    Released,

    Bookable,

    Booked,

    BookedDownloadable,
}

public sealed record GameAvailability
{
    public static GameAvailability Default { get; } = new();

    public ReleaseStanding Standing { get; init; } = ReleaseStanding.Released;

    public bool RequiresPurchase { get; init; }

    public bool RequiresSignIn { get; init; }

    public bool DownloadDisabled { get; init; }

    public bool ServiceStopped { get; init; }

    public bool BookingNoticeSeen { get; init; }

    internal static GameAvailability FromCatalog(Game? game, bool booked = false) => new()
    {
        ServiceStopped = game?.ServiceStopped is true,
        DownloadDisabled = game?.LauncherAccess == LauncherGameAccess.DownloadDisabled,
        Standing = game?.LauncherAccess switch
        {
            LauncherGameAccess.Bookable when booked => ReleaseStanding.Booked,
            LauncherGameAccess.Bookable => ReleaseStanding.Bookable,
            _ => ReleaseStanding.Released,
        },
    };

    internal bool AllowsDownload => !ServiceStopped && !DownloadDisabled &&
        Standing is ReleaseStanding.Released or ReleaseStanding.BookedDownloadable;
}

public sealed record MainButtonInputs
{
    public string AppCode { get; init; } = "";

    public GameAvailability Availability { get; init; } = GameAvailability.Default;

    public bool IsInstalled { get; init; }

    public bool UpdateAvailable { get; init; }

    public bool HasResumableDownload { get; init; }

    public bool NeedsRepair { get; init; }

    public LauncherOperation Operation { get; init; } = LauncherOperation.None;

    public OperationStatus Status { get; init; } = OperationStatus.Idle;

    public DownloadPhase Phase { get; init; } = DownloadPhase.Download;
    internal string? FailureKey { get; init; }

    public bool IsGameRunning { get; init; }

    public bool IsSignedIn { get; init; }

    public bool IsLaunching { get; init; }
}

public sealed record PreDownloadInputs
{
    public string AppCode { get; init; } = "";

    public bool IsOffered { get; init; }

    public bool IsComplete { get; init; }

    public bool HasResumableDownload { get; init; }

    public OperationStatus Status { get; init; } = OperationStatus.Idle;

    public DownloadPhase Phase { get; init; } = DownloadPhase.Download;
    internal string? FailureKey { get; init; }
}

public enum GameActionRequestKind
{

    SignIn,

    Purchase,

    Book,

    ChooseInstallPath,

    Error,

    Notice,

    LaunchBlocked,

    Warning,
}

public sealed record GameActionRequest
{
    public required GameActionRequestKind Kind { get; init; }
    public required string AppCode { get; init; }

    public string? MessageKey { get; init; }

    public string? Message { get; init; }

    public string? InstallPath { get; init; }

    public Uri? Uri { get; init; }
}

/// <summary>接收编排服务产生的游戏列表实时状态。</summary>
public interface IGameStateSink
{

    /// <summary>发布指定游戏的状态、进度和预下载标记。</summary>
    void ReportGameState(string appCode, GameState state, DownloadState? download, bool isPreDownload = false);
}

/// <summary>表示持有可中止和清理暂存数据的服务。</summary>
public interface IStagedDataOwner
{

    /// <summary>获取当前是否存在不能直接清理的活动任务。</summary>
    bool IsBusy { get; }

    bool IsBusyFor(string appCode) => IsBusy;

    /// <summary>中止活动任务并放弃受管暂存工作。</summary>
    Task AbandonStagedWorkAsync(CancellationToken cancellationToken = default);

    Task AbandonStagedWorkAsync(string? appCode, CancellationToken cancellationToken) =>
        AbandonStagedWorkAsync(cancellationToken);

    Task RefreshAsync(string? appCode, CancellationToken cancellationToken) => Task.CompletedTask;
}
