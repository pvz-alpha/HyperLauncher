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
}

public sealed record MainButtonInputs
{
    public string Uuid { get; init; } = "";

    public GameAvailability Availability { get; init; } = GameAvailability.Default;

    public bool IsInstalled { get; init; }

    public bool UpdateAvailable { get; init; }

    public bool HasResumableDownload { get; init; }

    public bool NeedsRepair { get; init; }

    public LauncherOperation Operation { get; init; } = LauncherOperation.None;

    public OperationStatus Status { get; init; } = OperationStatus.Idle;

    public DownloadPhase Phase { get; init; } = DownloadPhase.Download;

    public bool IsGameRunning { get; init; }

    public bool IsSignedIn { get; init; }

    public bool IsLaunching { get; init; }
}

public sealed record PreDownloadInputs
{
    public string Uuid { get; init; } = "";

    public bool IsOffered { get; init; }

    public bool IsComplete { get; init; }

    public bool HasResumableDownload { get; init; }

    public OperationStatus Status { get; init; } = OperationStatus.Idle;

    public DownloadPhase Phase { get; init; } = DownloadPhase.Download;
}

public enum GameActionRequestKind
{

    SignIn,

    Purchase,

    Book,

    ChooseInstallPath,

    Error,
}

public sealed record GameActionRequest
{
    public required GameActionRequestKind Kind { get; init; }
    public required string Uuid { get; init; }

    public string? MessageKey { get; init; }

    public string? Message { get; init; }

    public Uri? Uri { get; init; }
}

public interface IGameStateSink
{

    void ReportGameState(string uuid, GameState state, DownloadState? download, bool isPreDownload = false);
}

public interface IStagedDataOwner
{

    bool IsBusy { get; }

    Task AbandonStagedWorkAsync(CancellationToken cancellationToken = default);
}
