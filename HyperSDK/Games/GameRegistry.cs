using System.Collections.Concurrent;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Install;
using HyperSDK.Orchestration;

namespace HyperSDK.Games;

public sealed class GameRegistry : IGameRegistry, IDisposable
{
    private readonly BootstrapContext _bootstrap;
    //private readonly Func<IGameCatalogService?> _catalog;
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
        ISettingsService settings,
        GameRegistryOptions? options = null,
        ITelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(settings);

        _bootstrap = bootstrap;
        _settings = settings;
        _options = options ?? GameRegistryOptions.Default;
        _telemetry = telemetry;
    }

    public IObservable<IReadOnlyList<InstalledGame>> Installed => _installed;

    public IReadOnlyList<InstalledGame> Current => _installed.Value;

    public InstalledGame? Find(string appCode)
    {
        var key = CanonicalAppCode(appCode);
        return _installed.Value.FirstOrDefault(g => string.Equals(g.AppCode, key, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<InstalledGame> FindAll(string appCode)
    {
        var selected = Find(appCode);
        if (selected is null) return [];

        return selected.Installations.Count == 0
            ? [selected]
            : [.. selected.Installations.Select(ToInstalledGame)];
    }

    public async Task<bool> SelectInstallationAsync(
        string appCode, string channelId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        var selected = Find(appCode);
        var variant = selected?.Installations.FirstOrDefault(item =>
            string.Equals(item.ChannelId, channelId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.ChannelId, ChannelKey(channelId), StringComparison.OrdinalIgnoreCase));
        if (selected is null || variant is null) return false;

        await _settings.UpdateGameAsync(
            appCode,
            current => current with
            {
                AppCode = appCode,
                InstallPath = variant.InstallPath,
                InstalledVersion = variant.Version ?? current.InstalledVersion,
                ServerId = channelId,
            },
            cancellationToken).ConfigureAwait(false);

        var merged = MergeInstallations(appCode, selected.Installations, variant);
        var current = Current;
        var index = -1;
        for (var i = 0; i < current.Count; i++)
        {
            if (string.Equals(current[i].AppCode, appCode, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }
        if (index < 0)
        {
            Publish([.. current, merged]);
        }
        else
        {
            var next = current.ToArray();
            next[index] = merged;
            Publish(next);
        }
        return true;
    }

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

        var appCode = CanonicalAppCode(game.AppCode);
        var previous = Find(appCode);
        var installation = ToInstallation(game);
        if (previous?.Installations.FirstOrDefault(item => string.Equals(
                item.InstallPath, installation.InstallPath, StringComparison.OrdinalIgnoreCase)) is { } old)
        {
            installation = installation with
            {
                ChannelId = installation.ChannelId ?? old.ChannelId,
                Channel = installation.Channel ?? old.Channel,
                SubChannel = installation.SubChannel ?? old.SubChannel,
            };
        }
        var variants = (previous?.Installations ?? [])
            .Where(item => !string.Equals(item.InstallPath, installation.InstallPath, StringComparison.OrdinalIgnoreCase))
            .Append(installation)
            .ToArray();

        await _settings.UpdateGameAsync(
            appCode,
            current => current with
            {
                AppCode = appCode,
                InstallPath = installation.InstallPath,
                InstalledVersion = installation.Version ?? current.InstalledVersion,
                ServerId = installation.ChannelId ?? current.ServerId,
            },
            cancellationToken).ConfigureAwait(false);

        Publish([.. Current.Where(g => !string.Equals(g.AppCode, appCode, StringComparison.OrdinalIgnoreCase)),
            MergeInstallations(appCode, variants, installation)]);
    }

    public async Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        appCode = CanonicalAppCode(appCode);
        var selected = Find(appCode);
        // 没有登记时不要创建一个空的设置项，也不要误发布其它游戏的快照。
        if (selected is null) return;

        var remaining = selected?.Installations
            .Where(item => !string.Equals(item.InstallPath, selected.InstallPath, StringComparison.OrdinalIgnoreCase))
            .ToArray() ?? [];

        await _settings.UpdateGameAsync(
            appCode,
            current => current with
            {
                AppCode = appCode,
                InstallPath = remaining.FirstOrDefault()?.InstallPath,
                InstalledVersion = remaining.FirstOrDefault()?.Version,
                ServerId = remaining.FirstOrDefault()?.ChannelId,
            },
            cancellationToken).ConfigureAwait(false);

        Publish([.. Current.Where(g => !string.Equals(g.AppCode, appCode, StringComparison.OrdinalIgnoreCase))
            .Concat(remaining.Length == 0
                ? []
                : [MergeInstallations(appCode, remaining, remaining[0])])]);
    }

    public async Task<long> MeasureSizeAsync(string appCode, CancellationToken cancellationToken = default)
    {
        var game = Find(appCode);
        if (game is null) return 0;

        var bytes = await DirectorySize.MeasureAsync(game.InstallPath, cancellationToken).ConfigureAwait(false);
        _measured[game.InstallPath] = bytes;
        ApplySize(appCode, bytes);
        return bytes;
    }

    private async Task<IReadOnlyList<InstalledGame>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var probed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, List<(GameInstallation Installation, InstallOrigin Origin)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (directory, origin) in CandidateDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!probed.Add(directory)) continue;

            var detected = await GameProbe.ProbeAsync(directory, origin, cancellationToken).ConfigureAwait(false);
            if (detected is null) continue;

            var installation = ToInstallation(detected);
            if (installation is null) continue;

            var appCode = installation.AppCode;
            if (!groups.TryGetValue(appCode, out var list))
                groups[appCode] = list = [];

            if (list.Any(item => string.Equals(
                    item.Installation.InstallPath, installation.InstallPath, StringComparison.OrdinalIgnoreCase)))
                continue;

            list.Add((installation, detected.Origin));
        }

        return [.. groups.Select(pair =>
        {
            var preferred = PreferredInstallation(pair.Key, pair.Value);
            return MergeInstallations(pair.Key, pair.Value.Select(item => item.Installation), preferred);
        })];
    }

    private IEnumerable<(string Directory, InstallOrigin Origin)> CandidateDirectories()
    {
        foreach (var game in KnownGames.All)
        {
            if (_settings.GetGame(game.AppCode).InstallPath is { Length: > 0 } recorded)
                yield return (recorded, InstallOrigin.Recorded);
        }

        foreach (var extra in _options.AdditionalRoots)
        {
            foreach (var directory in SelfAndChildren(extra))
                yield return (directory, InstallOrigin.Detected);
        }

        var installRoot = InstallLocations.ParentRoot(_settings);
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

    private GameInstallation? ToInstallation(DetectedInstall detected)
    {
        var appCode = ResolveAppCode(detected);
        if (string.IsNullOrWhiteSpace(appCode)) return null;

        var recorded = _settings.GetGame(appCode);

        return new GameInstallation
        {
            AppCode = appCode,
            InstallPath = detected.InstallPath,
            Version = detected.Version ?? (string.Equals(
                recorded.InstallPath, detected.InstallPath, StringComparison.OrdinalIgnoreCase)
                ? recorded.InstalledVersion
                : null),
            ExecutablePath = detected.ExecutablePath,
            SizeOnDisk = _measured.TryGetValue(detected.InstallPath, out var measured)
                ? measured
                : 0,
            InstalledAt = CreationTimeOf(detected.InstallPath),
            Channel = detected.Config?.Channel,
            SubChannel = detected.Config?.SubChannel,
            ChannelId = detected.ChannelId,
        };
    }

    private static GameInstallation ToInstallation(InstalledGame game) => new()
    {
        AppCode = CanonicalAppCode(game.AppCode),
        InstallPath = game.InstallPath,
        Version = game.Version,
        ExecutablePath = game.ExecutablePath,
        SizeOnDisk = game.SizeOnDisk,
        InstalledAt = game.InstalledAt,
        NeedsRepair = game.NeedsRepair,
        ChannelId = game.ChannelId,
        Channel = game.Channel,
        SubChannel = game.SubChannel,
    };

    private static InstalledGame ToInstalledGame(GameInstallation installation) => new()
    {
        AppCode = installation.AppCode,
        InstallPath = installation.InstallPath,
        Version = installation.Version,
        ExecutablePath = installation.ExecutablePath,
        SizeOnDisk = installation.SizeOnDisk,
        InstalledAt = installation.InstalledAt,
        NeedsRepair = installation.NeedsRepair,
        ChannelId = installation.ChannelId,
        Channel = installation.Channel,
        SubChannel = installation.SubChannel,
        Installations = [installation],
    };

    private static string? ResolveAppCode(DetectedInstall detected)
    {
        foreach (var candidate in (string?[])
                 [
                     detected.AppCode,
                     detected.Config?.AppCode,
                     detected.ProductName,
                 ])
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (KnownGames.ByIdentifier(candidate) is { } known) return known.AppCode;
            return candidate.Trim();
        }

        return null;
    }

    private static InstalledGame MergeInstallations(
        string appCode,
        IEnumerable<GameInstallation> installations,
        GameInstallation preferred)
    {
        var all = installations
            .GroupBy(item => item.InstallPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        return new InstalledGame
        {
            AppCode = appCode,
            InstallPath = preferred.InstallPath,
            Version = preferred.Version,
            ExecutablePath = preferred.ExecutablePath,
            SizeOnDisk = preferred.SizeOnDisk,
            InstalledAt = preferred.InstalledAt,
            NeedsRepair = preferred.NeedsRepair,
            ChannelId = preferred.ChannelId,
            Channel = preferred.Channel,
            SubChannel = preferred.SubChannel,
            Installations = all,
        };
    }

    private GameInstallation PreferredInstallation(
        string appCode, IReadOnlyList<(GameInstallation Installation, InstallOrigin Origin)> candidates)
    {
        var configuredSettings = _settings.GetGame(appCode);
        if (configuredSettings.InstallPath is { Length: > 0 } configuredPath &&
            candidates.FirstOrDefault(item => string.Equals(
                item.Installation.InstallPath, configuredPath, StringComparison.OrdinalIgnoreCase)) is { Installation: { } pathMatch })
            return pathMatch;

        var configured = configuredSettings.ServerId;
        if (configured is { Length: > 0 } && candidates.FirstOrDefault(item =>
                ChannelIdsMatch(item.Installation.ChannelId, configured)) is { Installation: { } channelMatch })
            return channelMatch;

        return candidates
            .OrderByDescending(item => item.Origin)
            .ThenBy(item => item.Installation.InstallPath, StringComparer.OrdinalIgnoreCase)
            .First().Installation;
    }

    private static string CanonicalAppCode(string value) =>
        KnownGames.ByIdentifier(value)?.AppCode ?? value.Trim();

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

        // 同一 appcode 可能有多个渠道目录；每个目录都要独立测量，否则切换后会长期显示 0。
        var pending = games
            .SelectMany(game => game.Installations.Count == 0
                ? [new GameInstallation
                {
                    AppCode = game.AppCode,
                    InstallPath = game.InstallPath,
                    Version = game.Version,
                    ExecutablePath = game.ExecutablePath,
                    SizeOnDisk = game.SizeOnDisk,
                    InstalledAt = game.InstalledAt,
                    NeedsRepair = game.NeedsRepair,
                    ChannelId = game.ChannelId,
                    Channel = game.Channel,
                    SubChannel = game.SubChannel,
                }]
                : game.Installations)
            .Where(item => item.SizeOnDisk <= 0)
            .ToArray();
        if (pending.Length == 0) return;

        var token = _sizeScan.Token;

        _ = Task.Run(async () =>
        {
            foreach (var installation in pending)
            {
                if (token.IsCancellationRequested) return;

                try
                {
                    var bytes = await DirectorySize.MeasureAsync(installation.InstallPath, token).ConfigureAwait(false);
                    _measured[installation.InstallPath] = bytes;
                    ApplySize(installation.AppCode, installation.InstallPath, bytes);
                }
                catch (OperationCanceledException) { return; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }, token);
    }

    private void ApplySize(string appCode, long bytes) =>
        ApplySize(appCode, Find(appCode)?.InstallPath, bytes);

    private void ApplySize(string appCode, string? installPath, long bytes)
    {
        lock (_publishLock)
        {
            if (_disposed) return;

            var current = _installed.Value;
            var index = -1;
            for (var i = 0; i < current.Count; i++)
            {
                if (!string.Equals(current[i].AppCode, appCode, StringComparison.Ordinal)) continue;
                index = i;
                break;
            }

            if (index < 0) return;

            var next = current.ToArray();
            var active = next[index];
            var targetPath = installPath ?? active.InstallPath;
            var installations = active.Installations
                .Select(item => string.Equals(item.InstallPath, targetPath, StringComparison.OrdinalIgnoreCase)
                    ? item with { SizeOnDisk = bytes }
                    : item)
                .ToArray();

            var activeChanged = string.Equals(active.InstallPath, targetPath, StringComparison.OrdinalIgnoreCase);
            if ((!activeChanged || active.SizeOnDisk == bytes) && installations.SequenceEqual(active.Installations))
                return;

            next[index] = active with
            {
                SizeOnDisk = activeChanged ? bytes : active.SizeOnDisk,
                Installations = installations,
            };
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

    private static string ChannelKey(string channelId)
    {
        var known = GameChannel.Known.FirstOrDefault(channel =>
            string.Equals(channel.Id, channelId, StringComparison.OrdinalIgnoreCase));
        return known is null ? channelId : $"{known.Channel}:{known.SubChannel}";
    }

    private static bool ChannelIdsMatch(string? detectedId, string configuredId)
    {
        if (string.IsNullOrWhiteSpace(detectedId)) return false;

        return string.Equals(detectedId, configuredId, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(detectedId, ChannelKey(configuredId), StringComparison.OrdinalIgnoreCase) ||
               string.Equals(configuredId, ChannelKey(detectedId), StringComparison.OrdinalIgnoreCase);
    }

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
