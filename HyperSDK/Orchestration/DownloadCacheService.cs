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

    public async Task<long> MeasureAsync(CancellationToken cancellationToken = default)
    {
        long total = 0;

        foreach (var directory in StagedDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += await DirectorySize.MeasureAsync(directory, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    public async Task<long> ClearAsync(CancellationToken cancellationToken = default) =>
        (await ClearAsync(null, cancellationToken).ConfigureAwait(false)).FreedBytes;

    public async Task<bool> ClearGameAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        return (await ClearAsync(appCode, cancellationToken).ConfigureAwait(false)).Completed;
    }

    private async Task<(long FreedBytes, bool Completed)> ClearAsync(string? appCode, CancellationToken cancellationToken)
    {
        bool HasWork() => _owners.Any(owner => appCode is null ? owner.IsBusy : owner.IsBusyFor(appCode));

        foreach (var owner in _owners)
        {
            await owner.AbandonStagedWorkAsync(appCode, cancellationToken).ConfigureAwait(false);
        }

        long freed = 0;
        var completed = true;

        foreach (var root in Roots(appCode))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasWork())
            {
                completed = false;
                break;
            }

            var directories = InstallLocations.StagedDirectories(root);
            var officialIds = OfficialStaging.CacheIds(root).ToArray();
            if (!directories.Any(DurableFile.DirectoryExists) && officialIds.Length == 0) continue;

            using var installLock = InstallLock.TryAcquire(root);
            if (installLock is null)
            {
                completed = false;
                continue;
            }
            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var size = appCode is null ? await DirectorySize.MeasureAsync(directory, cancellationToken)
                    .ConfigureAwait(false) : 0;
                if (DurableFile.TryDeleteDirectory(directory)) freed += size;
                else if (DurableFile.DirectoryExists(directory)) completed = false;
            }
            foreach (var id in officialIds)
            {
                if (!new OfficialUpdateState(root, id).Clear()) completed = false;
            }
        }

        foreach (var owner in _owners)
        {
            await owner.RefreshAsync(appCode, cancellationToken).ConfigureAwait(false);
        }

        return (freed, completed);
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
