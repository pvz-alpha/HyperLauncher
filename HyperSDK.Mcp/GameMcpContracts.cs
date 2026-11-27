namespace HyperSDK.Mcp;

public interface IGameMcpOperations
{
    Task<McpGame[]> ListGamesAsync(CancellationToken cancellationToken);

    Task<McpGameState?> GetGameStateAsync(string appCode, bool refresh, CancellationToken cancellationToken);

    Task<McpOperationResult> StartAsync(
        string appCode,
        McpGameAction action,
        string? installPath,
        CancellationToken cancellationToken);
}

public enum McpGameAction
{
    Install,
    Update,
    Launch,
    ResumeDownload,
    PreDownload,
    VerifyIntegrity,
    Uninstall,
}

public sealed record McpGame(
    string AppCode,
    string Name,
    string Publisher,
    bool IsSelected,
    McpInstallation[] Installations)
{
    /// <summary>跨语言稳定的英文产品名，便于 AI 在任意界面语言下识别游戏。</summary>
    public string? ProductName { get; init; }
}

public sealed record McpInstallation(
    string Path,
    string? Version,
    string? ChannelId,
    bool IsActive);

public sealed record McpGameState(
    string AppCode,
    string PrimaryState,
    string PreDownloadState,
    string? InstallPath,
    string? InstalledVersion,
    bool IsRunning,
    McpProgress? MainProgress,
    McpProgress? PreDownloadProgress)
{
    public string UpdateStatus { get; init; } = "unknown";
    public McpOperationResult? LastRequest { get; init; }
}

public sealed record McpProgress(
    string Stage,
    long Completed,
    long Total,
    double BytesPerSecond);

public sealed record McpOperationResult(
    string Status,
    string? Message = null,
    string? OperationId = null);
