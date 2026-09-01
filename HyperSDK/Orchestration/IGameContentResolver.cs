using HyperSDK.Install;

namespace HyperSDK.Orchestration;

public sealed record GameVersionInfo
{
    public required string Uuid { get; init; }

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

/// <summary>把生产更新接口解析为安装、更新和预下载计划。</summary>
public interface IGameContentResolver
{

    /// <summary>获取指定游戏与当前安装版本对应的正式目标版本。</summary>
    Task<GameVersionInfo?> GetLatestAsync(string uuid, CancellationToken cancellationToken = default);

    /// <summary>获取指定游戏的预下载计划，并可强制刷新短时效元数据。</summary>
    Task<GameVersionInfo?> GetPreDownloadAsync(
        string uuid,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false);

    /// <summary>下载并解析目标版本的完整文件清单。</summary>
    Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default);
}

public sealed class UnavailableContentResolver : IGameContentResolver
{
    public static UnavailableContentResolver Instance { get; } = new();

    public Task<GameVersionInfo?> GetLatestAsync(string uuid, CancellationToken cancellationToken = default) =>
        Task.FromResult<GameVersionInfo?>(null);

    public Task<GameVersionInfo?> GetPreDownloadAsync(
        string uuid,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false) =>
        Task.FromResult<GameVersionInfo?>(null);

    public Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default) =>
        Task.FromResult<GameManifest?>(null);
}

public sealed class StaticGameContentResolver : IGameContentResolver
{
    private readonly Dictionary<string, (GameVersionInfo Version, GameManifest Manifest)> _latest =
        new(StringComparer.Ordinal);

    private readonly Dictionary<string, (GameVersionInfo Version, GameManifest Manifest)> _preload =
        new(StringComparer.Ordinal);

    public StaticGameContentResolver Add(GameVersionInfo version, GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(manifest);

        var target = version.IsPreDownload ? _preload : _latest;
        target[version.Uuid] = (version, manifest);
        return this;
    }

    public void Remove(string uuid)
    {
        _latest.Remove(uuid);
        _preload.Remove(uuid);
    }

    public Task<GameVersionInfo?> GetLatestAsync(string uuid, CancellationToken cancellationToken = default) =>
        Task.FromResult(_latest.TryGetValue(uuid, out var entry) ? entry.Version : null);

    public Task<GameVersionInfo?> GetPreDownloadAsync(
        string uuid,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false) =>
        Task.FromResult(_preload.TryGetValue(uuid, out var entry) ? entry.Version : null);

    public Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        var source = version.IsPreDownload ? _preload : _latest;
        return Task.FromResult(source.TryGetValue(version.Uuid, out var entry) ? entry.Manifest : null);
    }
}
