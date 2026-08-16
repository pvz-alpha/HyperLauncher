using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public enum MainButtonAction
{

    None,

    Install,

    Resume,

    Pause,

    Update,

    Repair,

    Launch,

    SignIn,

    Purchase,

    Book,
}

public static class MainButtonStateMachine
{

    // 状态按业务优先级解析，越靠前越应覆盖后续条件。
    public static MainButtonState Resolve(MainButtonInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var availability = inputs.Availability;

        if (availability.ServiceStopped) return MainButtonState.GameServiceStopped;

        if (inputs.Operation != LauncherOperation.None && IsLive(inputs.Status))
        {
            var running = ResolveRunning(inputs);
            if (running is { } state) return state;
        }

        if (inputs.IsLaunching) return MainButtonState.PrepareStartGame;

        if (inputs.Operation is LauncherOperation.Install or LauncherOperation.Update or LauncherOperation.Repair)
        {
            if (inputs.Status == OperationStatus.Paused) return MainButtonState.DownloadPaused;
            if (inputs.Status == OperationStatus.Faulted) return MainButtonState.DownloadExcept;
        }

        if (inputs.IsGameRunning) return MainButtonState.InGame;

        switch (availability.Standing)
        {
            case ReleaseStanding.Bookable:
                return MainButtonState.Unbook;

            case ReleaseStanding.Booked:
                return MainButtonState.Booked;
        }

        if (availability.RequiresPurchase) return MainButtonState.NeedPurchase;
        if (availability.RequiresSignIn && !inputs.IsSignedIn) return MainButtonState.NeedLogin;

        if (inputs.IsInstalled)
        {
            if (inputs.NeedsRepair) return MainButtonState.ContinueDownload;
            return inputs.UpdateAvailable ? MainButtonState.UpdateGame : MainButtonState.StartGame;
        }

        if (availability.DownloadDisabled) return MainButtonState.DisableDownload;

        return inputs.HasResumableDownload ? MainButtonState.ContinueDownload : MainButtonState.DownloadGame;
    }

    // 将进行中的后台阶段映射为用户可见状态。
    private static MainButtonState? ResolveRunning(MainButtonInputs inputs)
    {
        if (inputs.Status == OperationStatus.Queued) return MainButtonState.QueuingDownload;

        if (inputs.Operation == LauncherOperation.Verify) return MainButtonState.CheckingGameComplete;
        if (inputs.Operation == LauncherOperation.Launch) return MainButtonState.PrepareStartGame;
        if (inputs.Operation == LauncherOperation.Uninstall) return MainButtonState.Installing;

        return inputs.Phase switch
        {
            DownloadPhase.Download => MainButtonState.Downloading,
            DownloadPhase.Check => MainButtonState.CheckingDownloadZip,
            DownloadPhase.Decompress or DownloadPhase.Copy => MainButtonState.Installing,
            DownloadPhase.GameCompleteCheck => MainButtonState.CheckingGameComplete,
            _ => MainButtonState.Downloading,
        };
    }

    private static bool IsLive(OperationStatus status) =>
        status is OperationStatus.Queued or OperationStatus.Running;

    // 无交互含义的展示状态统一映射为 None。
    public static MainButtonAction ActionFor(MainButtonState state) => state switch
    {
        MainButtonState.DownloadGame => MainButtonAction.Install,
        MainButtonState.ContinueDownload => MainButtonAction.Resume,
        MainButtonState.Downloading => MainButtonAction.Pause,
        MainButtonState.DownloadPaused => MainButtonAction.Resume,
        MainButtonState.QueuingDownload => MainButtonAction.Pause,
        MainButtonState.DownloadExcept => MainButtonAction.Resume,
        MainButtonState.UpdateGame => MainButtonAction.Update,
        MainButtonState.StartGame => MainButtonAction.Launch,
        MainButtonState.NeedLogin => MainButtonAction.SignIn,
        MainButtonState.NeedPurchase => MainButtonAction.Purchase,
        MainButtonState.Unbook => MainButtonAction.Book,

        _ => MainButtonAction.None,
    };

    public static bool IsDisabled(MainButtonState state) => state is
        MainButtonState.InGame or
        MainButtonState.Booked or
        MainButtonState.GameServiceStopped or
        MainButtonState.DisableDownload;

    public static bool IsBusy(MainButtonState state) => state is
        MainButtonState.CheckingDownloadZip or
        MainButtonState.CheckingGameComplete or
        MainButtonState.Installing or
        MainButtonState.PrepareStartGame;

    public static GameState GameStateFor(MainButtonState state) => state switch
    {
        MainButtonState.Downloading or
        MainButtonState.CheckingDownloadZip or
        MainButtonState.Installing => GameState.Download,

        MainButtonState.QueuingDownload => GameState.Queue,
        MainButtonState.DownloadPaused => GameState.Pause,
        MainButtonState.DownloadExcept => GameState.Except,

        MainButtonState.StartGame or
        MainButtonState.InGame or
        MainButtonState.PrepareStartGame or
        MainButtonState.UpdateGame or
        MainButtonState.CheckingGameComplete => GameState.Installed,

        MainButtonState.Unbook => GameState.Booked,
        MainButtonState.Booked => GameState.Booked,

        _ => GameState.Uninstalled,
    };
}

public static class PreDownloadStateMachine
{
    public static PreDownloadState Resolve(PreDownloadInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        if (!inputs.IsOffered) return PreDownloadState.None;
        if (inputs.IsComplete) return PreDownloadState.PreDownloadFinish;

        switch (inputs.Status)
        {
            case OperationStatus.Queued:
                return PreDownloadState.QueuingDownload;

            case OperationStatus.Running:
                return inputs.Phase == DownloadPhase.Check
                    ? PreDownloadState.CheckingDownloadZip
                    : PreDownloadState.Downloading;

            case OperationStatus.Paused:
                return PreDownloadState.DownloadPaused;

            case OperationStatus.Faulted:
                return PreDownloadState.DownloadExcept;
        }

        return inputs.HasResumableDownload
            ? PreDownloadState.ContinueDownload
            : PreDownloadState.DownloadGame;
    }

    public static MainButtonAction ActionFor(PreDownloadState state) => state switch
    {
        PreDownloadState.DownloadGame => MainButtonAction.Install,
        PreDownloadState.ContinueDownload => MainButtonAction.Resume,
        PreDownloadState.Downloading => MainButtonAction.Pause,
        PreDownloadState.QueuingDownload => MainButtonAction.Pause,
        PreDownloadState.DownloadPaused => MainButtonAction.Resume,
        PreDownloadState.DownloadExcept => MainButtonAction.Resume,
        _ => MainButtonAction.None,
    };
}
