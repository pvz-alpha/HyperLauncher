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

public interface IGameContentResolver
{

    Task<GameVersionInfo?> GetLatestAsync(string uuid, CancellationToken cancellationToken = default);

    Task<GameVersionInfo?> GetPreDownloadAsync(string uuid, CancellationToken cancellationToken = default);

    Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default);
}

public sealed class UnavailableContentResolver : IGameContentResolver
{
    public static UnavailableContentResolver Instance { get; } = new();

    public Task<GameVersionInfo?> GetLatestAsync(string uuid, CancellationToken cancellationToken = default) =>
        Task.FromResult<GameVersionInfo?>(null);

    public Task<GameVersionInfo?> GetPreDownloadAsync(string uuid, CancellationToken cancellationToken = default) =>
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

    public Task<GameVersionInfo?> GetPreDownloadAsync(string uuid, CancellationToken cancellationToken = default) =>
        Task.FromResult(_preload.TryGetValue(uuid, out var entry) ? entry.Version : null);

    public Task<GameManifest?> GetManifestAsync(GameVersionInfo version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        var source = version.IsPreDownload ? _preload : _latest;
        return Task.FromResult(source.TryGetValue(version.Uuid, out var entry) ? entry.Manifest : null);
    }
}
