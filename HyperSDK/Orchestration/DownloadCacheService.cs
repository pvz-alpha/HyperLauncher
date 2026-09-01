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
    private readonly BootstrapContext? _bootstrap;
    private readonly IReadOnlyList<IStagedDataOwner> _owners;

    public DownloadCacheService(
        IGameRegistry registry,
        IGameCatalogService? catalog = null,
        ISettingsService? settings = null,
        BootstrapContext? bootstrap = null,
        IReadOnlyList<IStagedDataOwner>? owners = null)
    {
        ArgumentNullException.ThrowIfNull(registry);

        _registry = registry;
        _catalog = catalog;
        _settings = settings;
        _bootstrap = bootstrap;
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

    public async Task<long> ClearAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return 0;

        foreach (var owner in _owners)
        {
            await owner.AbandonStagedWorkAsync(cancellationToken).ConfigureAwait(false);
        }

        long freed = 0;

        foreach (var directory in StagedDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var size = await DirectorySize.MeasureAsync(directory, cancellationToken).ConfigureAwait(false);
            if (size == 0 && !DurableFile.DirectoryExists(directory)) continue;

            if (DurableFile.TryDeleteDirectory(directory)) freed += size;
        }

        foreach (var preDownload in _owners.OfType<IPreDownloadService>())
        {
            await preDownload.RefreshAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return freed;
    }

    public IReadOnlyList<string> StagedDirectories()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var installed in _registry.Current)
        {
            if (installed.InstallPath is { Length: > 0 } path) Add(roots, path);
        }

        foreach (var game in _catalog?.Current ?? [])
        {
            Add(roots, InstallLocations.Resolve(game, _registry, _settings, _bootstrap));
        }

        foreach (var discovered in InstallLocations.DiscoverRoots(_settings, _bootstrap))
        {
            Add(roots, discovered);
        }

        var directories = new List<string>(roots.Count * 3);
        foreach (var root in roots) directories.AddRange(InstallLocations.StagedDirectories(root));
        return directories;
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
