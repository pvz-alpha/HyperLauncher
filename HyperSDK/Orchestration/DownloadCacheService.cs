using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public sealed class DownloadCacheService : IDownloadCacheService
{
    private readonly IGameRegistry _registry;
    private readonly IGameCatalogService? _catalog;
    private readonly ISettingsService? _settings;
    private readonly IReadOnlyList<IStagedDataOwner> _owners;

    public DownloadCacheService(
        IGameRegistry registry,
        IGameCatalogService? catalog = null,
        ISettingsService? settings = null,
        IReadOnlyList<IStagedDataOwner>? owners = null)
    {
        ArgumentNullException.ThrowIfNull(registry);

        _registry = registry;
        _catalog = catalog;
        _settings = settings;
        _owners = owners ?? [];
    }

    public bool IsBusy
    {
        get
        {
            foreach (var owner in _owners)
            {
                if (owner.IsBusy) return true;
            }

            return false;
        }
    }

    public Task<long> MeasureAsync(CancellationToken cancellationToken = default) =>
        MeasureAsync(null, cancellationToken);

    public Task<long> MeasureGameAsync(string appCode, CancellationToken cancellationToken = default) =>
        MeasureAsync(appCode, cancellationToken);

    private async Task<long> MeasureAsync(string? appCode, CancellationToken cancellationToken)
    {
        long total = 0;

        foreach (var directory in Roots(appCode).SelectMany(InstallLocations.StagedDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += await DirectorySize.MeasureAsync(directory, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    public Task<long> ClearAsync(CancellationToken cancellationToken = default) =>
        ClearAsync(null, cancellationToken);

    public Task<long> ClearGameAsync(string appCode, CancellationToken cancellationToken = default) =>
        ClearAsync(appCode, cancellationToken);

    private async Task<long> ClearAsync(string? appCode, CancellationToken cancellationToken)
    {
        bool HasWork() => _owners.Any(owner => appCode is null ? owner.IsBusy : owner.IsBusyFor(appCode));
        if (HasWork()) return 0;

        foreach (var owner in _owners)
        {
            await owner.AbandonStagedWorkAsync(appCode, cancellationToken).ConfigureAwait(false);
        }

        long freed = 0;

        foreach (var root in Roots(appCode))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasWork()) break;

            var directories = InstallLocations.StagedDirectories(root);
            if (!directories.Any(DurableFile.DirectoryExists)) continue;

            var store = new InstallStateStore(root);
            using var installLock = store.TryAcquireLock();
            if (installLock is null) continue;
            var state = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            // 未完成事务可能仍需要暂存文件及备份才能回滚。
            if (state?.Pending is not null || state is null && DurableFile.Exists(store.StateFile)) continue;

            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = await DirectorySize.MeasureAsync(directory, cancellationToken).ConfigureAwait(false);
                if (DurableFile.TryDeleteDirectory(directory)) freed += size;
            }
        }

        foreach (var owner in _owners)
        {
            await owner.RefreshAsync(appCode, cancellationToken).ConfigureAwait(false);
        }

        return freed;
    }

    public IReadOnlyList<string> StagedDirectories() => [.. Roots(null).SelectMany(InstallLocations.StagedDirectories)];

    private HashSet<string> Roots(string? appCode)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (appCode is not null)
        {
            var game = _catalog?.Find(appCode) ?? new Game { AppCode = appCode };
            Add(roots, InstallLocations.Resolve(game, _registry, _settings));
            return roots;
        }

        foreach (var installed in _registry.Current)
        {
            if (installed.InstallPath is { Length: > 0 } path) Add(roots, path);
            foreach (var alternative in installed.Installations) Add(roots, alternative.InstallPath);
        }

        foreach (var game in _catalog?.Current ?? [])
        {
            Add(roots, InstallLocations.Resolve(game, _registry, _settings));
        }

        foreach (var discovered in InstallLocations.DiscoverRoots(_settings))
        {
            Add(roots, discovered);
        }

        return roots;
    }

    private static void Add(HashSet<string> roots, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            roots.Add(Path.GetFullPath(path));
        }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
        catch (PathTooLongException) { }
    }
}
