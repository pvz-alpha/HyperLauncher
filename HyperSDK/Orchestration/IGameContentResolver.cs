using HyperSDK.Install;

namespace HyperSDK.Orchestration;

public sealed record GameVersionInfo
{
    internal string? OfficialCacheId { get; init; }
    internal string? GameFilesMd5 { get; init; }

    public required string AppCode { get; init; }

    public required string Version { get; init; }

    public string? Branch { get; init; }

    public required Uri FileUrlPrefix { get; init; }

    public Uri? PatchUrlPrefix { get; init; }

    public IReadOnlyList<PackageEntry>? Packages { get; init; }

    public IReadOnlyList<PatchEntry>? Patches { get; init; }

    public OfficialPatchPackage? OfficialPatch { get; init; }

    public OfficialPreDownloadPackage? OfficialPreDownload { get; init; }

    public long TotalBytes { get; init; }

    public bool IsPreDownload { get; init; }
}

public enum GameUpdateStatus
{
    Unknown,
    Current,
    UpdateAvailable,
}

public closed record PreDownloadPlan
{
    public sealed record Available(GameVersionInfo Version) : PreDownloadPlan;

    public sealed record Expired : PreDownloadPlan;

    public sealed record Unavailable : PreDownloadPlan;
}

/// <summary>把生产更新接口解析为安装、更新和预下载计划。</summary>
public interface IGameContentResolver
{

    /// <summary>获取指定游戏与当前安装版本对应的正式目标版本。</summary>
    Task<GameVersionInfo?> GetLatestAsync(string appCode, CancellationToken cancellationToken = default);

    Task<GameVersionInfo?> GetInstallAsync(string appCode, string destination, CancellationToken cancellationToken = default) =>
        GetLatestAsync(appCode, cancellationToken);

    /// <summary>判定指定安装版本是否需要正式更新。</summary>
    async Task<GameUpdateStatus> CheckUpdateAsync(
        string appCode, string installedVersion, CancellationToken cancellationToken = default)
    {
        var latest = await GetLatestAsync(appCode, cancellationToken).ConfigureAwait(false);
        if (latest is null) return GameUpdateStatus.Unknown;
        return string.Equals(installedVersion, latest.Version, StringComparison.Ordinal)
            ? GameUpdateStatus.Current
            : GameUpdateStatus.UpdateAvailable;
    }

    /// <summary>获取指定游戏的预下载计划，并可强制刷新短时效元数据。</summary>
    Task<GameVersionInfo?> GetPreDownloadAsync(
        string appCode,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    /// <summary>刷新预下载计划，区分服务端确认结束和未能取得有效响应。</summary>
    async Task<PreDownloadPlan> CheckPreDownloadAsync(string appCode, CancellationToken cancellationToken = default) =>
        await GetPreDownloadAsync(appCode, forceRefresh: true, cancellationToken).ConfigureAwait(false) is { } version
            ? new PreDownloadPlan.Available(version)
            : new PreDownloadPlan.Unavailable();

    /// <summary>下载并解析目标版本的完整文件清单。</summary>
    Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default);
}

public sealed class UnavailableContentResolver : IGameContentResolver
{
    public static UnavailableContentResolver Instance { get; } = new();

    public Task<GameVersionInfo?> GetLatestAsync(string appCode, CancellationToken cancellationToken = default) =>
        Task.FromResult<GameVersionInfo?>(null);

    public Task<GameVersionInfo?> GetPreDownloadAsync(
        string appCode,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<GameVersionInfo?>(null);

    public Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default) =>
        Task.FromResult<GameManifest?>(null);
}

public sealed class StaticGameContentResolver : IGameContentResolver
{
    private readonly Dictionary<string, (GameVersionInfo Version, GameManifest Manifest)> _latest =
        [with(StringComparer.Ordinal)];

    private readonly Dictionary<string, (GameVersionInfo Version, GameManifest Manifest)> _preload =
        [with(StringComparer.Ordinal)];

    public StaticGameContentResolver Add(GameVersionInfo version, GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(manifest);

        var target = version.IsPreDownload ? _preload : _latest;
        target[version.AppCode] = (version, manifest);
        return this;
    }

    public void Remove(string appCode)
    {
        _latest.Remove(appCode);
        _preload.Remove(appCode);
    }

    public Task<GameVersionInfo?> GetLatestAsync(string appCode, CancellationToken cancellationToken = default) =>
        Task.FromResult(_latest.TryGetValue(appCode, out var entry) ? entry.Version : null);

    public Task<GameVersionInfo?> GetPreDownloadAsync(
        string appCode,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_preload.TryGetValue(appCode, out var entry) ? entry.Version : null);

    public Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        var source = version.IsPreDownload ? _preload : _latest;
        return Task.FromResult(source.TryGetValue(version.AppCode, out var entry) ? entry.Manifest : null);
    }
}
