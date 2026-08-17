using System.Collections.Concurrent;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Install;
using HyperSDK.Orchestration;

namespace HyperSDK.Games;

public sealed class GameRegistry : IGameRegistry, IDisposable
{
    private readonly BootstrapContext _bootstrap;
    private readonly Func<IGameCatalogService?> _catalog;
    private readonly ISettingsService _settings;
    private readonly GameRegistryOptions _options;
    private readonly ITelemetry? _telemetry;

    private readonly StateSignal<IReadOnlyList<InstalledGame>> _installed = new([]);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _measured = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _publishLock = new();

    private CancellationTokenSource _sizeScan = new();
    private bool _disposed;

    public GameRegistry(
        BootstrapContext bootstrap,
        IGameCatalogService catalog,
        ISettingsService settings,
        GameRegistryOptions? options = null,
        ITelemetry? telemetry = null)
        : this(bootstrap, CatalogAccessor(catalog), settings, options, telemetry)
    {
    }

    public GameRegistry(
        BootstrapContext bootstrap,
        Func<IGameCatalogService?> catalog,
        ISettingsService settings,
        GameRegistryOptions? options = null,
        ITelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(settings);

        _bootstrap = bootstrap;
        _catalog = catalog;
        _settings = settings;
        _options = options ?? GameRegistryOptions.Default;
        _telemetry = telemetry;
    }

    private static Func<IGameCatalogService?> CatalogAccessor(IGameCatalogService catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return () => catalog;
    }

    private IGameCatalogService? Catalog
    {
        get
        {

            try { return _catalog(); }
            catch (InvalidOperationException) { return null; }
        }
    }

    public IObservable<IReadOnlyList<InstalledGame>> Installed => _installed;

    public IReadOnlyList<InstalledGame> Current => _installed.Value;

    public InstalledGame? Find(string uuid) =>
        _installed.Value.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.Ordinal));

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var found = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
            Publish(found);
            StartSizeScan(found);

            _telemetry?.Event("launcher_registry_scan", new Dictionary<string, string>
            {
                ["installed_count"] = found.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _settings.UpdateGameAsync(
            game.Uuid,
            current => current with
            {
                Uuid = game.Uuid,
                InstallPath = game.InstallPath,
                InstalledVersion = game.Version ?? current.InstalledVersion,
            },
            cancellationToken).ConfigureAwait(false);

        Publish([.. Current.Where(g => !SameGame(g, game)), game]);
    }

    public async Task UnregisterAsync(string uuid, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _settings.UpdateGameAsync(
            uuid,
            current => current with { InstallPath = null, InstalledVersion = null },
            cancellationToken).ConfigureAwait(false);

        Publish([.. Current.Where(g => !string.Equals(g.Uuid, uuid, StringComparison.Ordinal))]);
    }

    public async Task<long> MeasureSizeAsync(string uuid, CancellationToken cancellationToken = default)
    {
        var game = Find(uuid);
        if (game is null) return 0;

        var bytes = await DirectorySize.MeasureAsync(game.InstallPath, cancellationToken).ConfigureAwait(false);
        _measured[game.InstallPath] = bytes;
        ApplySize(uuid, bytes);
        return bytes;
    }

    private async Task<IReadOnlyList<InstalledGame>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var probed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var best = new Dictionary<string, (InstalledGame Game, InstallOrigin Origin)>(StringComparer.Ordinal);

        foreach (var (directory, origin) in CandidateDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!probed.Add(directory)) continue;

            var detected = await GameProbe.ProbeAsync(directory, origin, cancellationToken).ConfigureAwait(false);
            if (detected is null) continue;

            var game = ToInstalledGame(detected);
            if (game is null) continue;

            if (best.TryGetValue(game.Uuid, out var existing) && existing.Origin >= detected.Origin) continue;

            best[game.Uuid] = (game, detected.Origin);
        }

        var order = CatalogueOrder();
        return
        [
            .. best.Values
                .Select(e => e.Game)
                .OrderBy(g => order.TryGetValue(g.Uuid, out var i) ? i : int.MaxValue)
                .ThenBy(g => g.Uuid, StringComparer.Ordinal)
        ];
    }

    private IEnumerable<(string Directory, InstallOrigin Origin)> CandidateDirectories()
    {
        foreach (var extra in _options.AdditionalRoots)
        {
            foreach (var directory in SelfAndChildren(extra))
                yield return (directory, InstallOrigin.Detected);
        }

        foreach (var game in Catalog?.Current ?? [])
        {
            var recorded = _settings.GetGame(game.Uuid).InstallPath;
            if (!string.IsNullOrWhiteSpace(recorded))
                yield return (recorded, InstallOrigin.Recorded);
        }

        var installRoot = InstallLocations.ParentRoot(_settings, _bootstrap);
        if (!string.IsNullOrWhiteSpace(installRoot))
        {
            foreach (var directory in Children(installRoot))
                yield return (directory, InstallOrigin.Recorded);
        }

        if (!_options.DiscoverOfficialInstallation) yield break;

        var launcherRoots = _options.OfficialLauncherRoots
            ?? OfficialInstallLocator.FindLauncherRoots(_bootstrap.OfficialIdentityKey);

        foreach (var launcherRoot in launcherRoots)
        {
            foreach (var directory in OfficialInstallLocator.EnumerateGameDirectories(launcherRoot))
                yield return (directory, InstallOrigin.Official);
        }
    }

    private static IEnumerable<string> SelfAndChildren(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) yield break;

        yield return directory;
        foreach (var child in Children(directory)) yield return child;
    }

    private static IReadOnlyList<string> Children(string directory)
    {
        if (!DurableFile.DirectoryExists(directory)) return [];

        try
        {
            return [.. Directory.EnumerateDirectories(LongPath.Io(directory))];
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private InstalledGame? ToInstalledGame(DetectedInstall detected)
    {
        var uuid = ResolveUuid(detected);
        if (string.IsNullOrEmpty(uuid)) return null;

        var state = detected.State;
        var recorded = _settings.GetGame(uuid);

        return new InstalledGame
        {
            Uuid = uuid,
            InstallPath = detected.InstallPath,

            Version = state?.Version ?? detected.Config?.Version ?? recorded.InstalledVersion,
            ExecutablePath = detected.ExecutablePath,
            SizeOnDisk = _measured.TryGetValue(detected.InstallPath, out var measured)
                ? measured
                : detected.RecordedSize ?? 0,
            InstalledAt = state?.InstalledAt ?? CreationTimeOf(detected.InstallPath),

            NeedsRepair = state is not null && (state.WasInterrupted || !state.IsInstalled),
        };
    }

    private string? ResolveUuid(DetectedInstall detected)
    {
        foreach (var candidate in (string?[])
                 [
                     detected.State?.GameId,
                     detected.Config?.Uuid,
                     detected.Config?.AppCode,
                     detected.AppCode,
                     detected.ProductName,
                 ])
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (MatchCatalogue(candidate) is { } uuid) return uuid;
            if (KnownGames.ByIdentifier(candidate) is { } known) return known.Uuid;
        }

        return detected.State?.GameId ?? detected.AppCode ?? detected.Config?.Uuid;
    }

    private string? MatchCatalogue(string candidate)
    {
        if (Catalog is not { } catalog) return null;
        if (catalog.Find(candidate) is not null) return candidate;

        foreach (var game in catalog.Current)
        {
            if (string.Equals(game.AppCode, candidate, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(game.GameName, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return game.Uuid;
            }
        }

        return null;
    }

    private Dictionary<string, int> CatalogueOrder()
    {
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        var index = 0;
        foreach (var game in Catalog?.Current ?? []) order.TryAdd(game.Uuid, index++);
        return order;
    }

    private static DateTimeOffset? CreationTimeOf(string directory)
    {
        try
        {
            var info = new DirectoryInfo(LongPath.Io(directory));
            return info.Exists ? new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private void StartSizeScan(IReadOnlyList<InstalledGame> games)
    {
        var previous = Interlocked.Exchange(ref _sizeScan, new CancellationTokenSource());
        previous.Cancel();
        previous.Dispose();

        if (!_options.MeasureSizes) return;

        var pending = games.Where(g => g.SizeOnDisk <= 0).ToArray();
        if (pending.Length == 0) return;

        var token = _sizeScan.Token;

        _ = Task.Run(async () =>
        {
            foreach (var game in pending)
            {
                if (token.IsCancellationRequested) return;

                try
                {
                    var bytes = await DirectorySize.MeasureAsync(game.InstallPath, token).ConfigureAwait(false);
                    _measured[game.InstallPath] = bytes;
                    ApplySize(game.Uuid, bytes);
                }
                catch (OperationCanceledException) { return; }
            }
        }, token);
    }

    private void ApplySize(string uuid, long bytes)
    {
        lock (_publishLock)
        {
            if (_disposed) return;

            var current = _installed.Value;
            var index = -1;
            for (var i = 0; i < current.Count; i++)
            {
                if (!string.Equals(current[i].Uuid, uuid, StringComparison.Ordinal)) continue;
                index = i;
                break;
            }

            if (index < 0 || current[index].SizeOnDisk == bytes) return;

            var next = current.ToArray();
            next[index] = next[index] with { SizeOnDisk = bytes };
            _installed.OnNext(next);
        }
    }

    private void Publish(IReadOnlyList<InstalledGame> games)
    {
        lock (_publishLock)
        {
            if (_disposed) return;
            _installed.OnNext(games);
        }
    }

    private static bool SameGame(InstalledGame a, InstalledGame b) =>
        string.Equals(a.Uuid, b.Uuid, StringComparison.Ordinal);

    public void Dispose()
    {
        lock (_publishLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        var scan = Interlocked.Exchange(ref _sizeScan, new CancellationTokenSource());
        scan.Cancel();
        scan.Dispose();
        _sizeScan.Dispose();

        _installed.Dispose();
        _refreshGate.Dispose();
    }
}
