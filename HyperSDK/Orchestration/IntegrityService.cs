using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;

using InstallVerification = HyperSDK.Install.VerificationReport;

namespace HyperSDK.Orchestration;

/// <summary>
/// 以远程清单为依据验证和修复已安装文件；进度经适配后复用下载展示模型。
/// </summary>
public sealed class IntegrityService : IIntegrityService
{
    private readonly IGameRegistry _registry;
    private readonly DownloadHost _host;
    private readonly IGameContentResolver _content;
    private readonly IGameSelectionService? _selection;
    private readonly ISettingsService? _settings;
    private readonly ITelemetry? _telemetry;

    public IntegrityService(
        IGameRegistry registry,
        DownloadHost host,
        IGameContentResolver? content = null,
        IGameSelectionService? selection = null,
        ISettingsService? settings = null,
        ITelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(host);

        _registry = registry;
        _host = host;
        _content = content ?? UnavailableContentResolver.Instance;
        _selection = selection;
        _settings = settings;
        _telemetry = telemetry;
    }

    public bool SizeOnly { get; init; }

    public async Task<IntegrityReport> VerifyAsync(
        string appCode,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);

        var installation = _registry.Find(appCode);
        var root = ResolveRoot(appCode, installation)
                   ?? throw new InstallException("No game installation directory is available.");
        if (!DurableFile.DirectoryExists(root))
            throw new InstallException("The game installation directory is missing.");

        var config = await GameConfigReader.TryReadAsync(root, cancellationToken).ConfigureAwait(false);
        if (config?.Version is not null && installation?.Version is not null &&
            !string.Equals(config.Version, installation.Version, StringComparison.Ordinal))
            throw new InstallException("The installed game version changed before verification.");

        var manifest = await LoadManifestAsync(appCode, root, config?.Version ?? installation?.Version, cancellationToken)
            .ConfigureAwait(false);

        var installer = new GameInstaller(new LocalFileDownloader(), null, _host.CreateInstallerOptions());

        var report = await installer
            .VerifyAsync(
                new VerifyRequest { InstallRoot = root, Manifest = manifest, SizeOnly = SizeOnly },
                Adapt(progress),
                cancellationToken)
            .ConfigureAwait(false);

        if (config != await GameConfigReader.TryReadAsync(root, cancellationToken).ConfigureAwait(false))
            throw new InstallException("The game installation changed during verification.");

        _telemetry?.Event("game_complete_check", new Dictionary<string, string>
        {
            ["app_code"] = appCode,
            ["checked"] = report.FilesChecked.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["damaged"] = report.Damaged.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

        return Project(appCode, report) with
        {
            CheckedInstallation = installation,
            CheckedConfig = config,
            CheckedManifest = manifest,
        };
    }

    public async Task RepairAsync(
        string appCode,
        IntegrityReport report,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default,
        IFileDownloader? downloader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        ArgumentNullException.ThrowIfNull(report);

        if (report.IsHealthy) return;

        var installation = _registry.Find(appCode);
        if (!string.Equals(report.AppCode, appCode, StringComparison.Ordinal) ||
            report.CheckedInstallation is { } checkedInstall &&
            (installation is null ||
             !string.Equals(checkedInstall.InstallPath, installation.InstallPath, StringComparison.OrdinalIgnoreCase) ||
             checkedInstall.Version != installation.Version || checkedInstall.Channel != installation.Channel ||
             checkedInstall.SubChannel != installation.SubChannel))
            throw new InstallException("The installation changed after verification.");

        var root = ResolveRoot(appCode, installation)
                   ?? throw new InstallException($"'{appCode}' has no resolvable install directory.");

        if (InstallLocations.IsOfficialLauncherPath(root) && report.CheckedInstallation is null)
            throw new InstallException("No verified game installation is available to repair.");

        if (report.CheckedManifest is not null &&
            report.CheckedConfig != await GameConfigReader.TryReadAsync(root, cancellationToken).ConfigureAwait(false))
            throw new InstallException("The game installation changed after verification.");

        var manifest = report.CheckedManifest ??
            await LoadManifestAsync(appCode, root, installation?.Version, cancellationToken).ConfigureAwait(false);
        var version = await GetMatchingBuildAsync(appCode, installation?.Version, cancellationToken)
            .ConfigureAwait(false);

        using var ownedDownloader = downloader is null
            ? _host.CreateFileDownloader()
            : null;
        var installer = new GameInstaller(downloader ?? ownedDownloader!, null, _host.CreateInstallerOptions());

        var result = await installer
            .RepairAsync(
                new RepairRequest
                {
                    InstallRoot = root,
                    Manifest = manifest,
                    FileUrlPrefix = version.FileUrlPrefix,
                    InstalledVersion = version.Version,
                    Verification = Reconstruct(manifest, report),
                    StagingRoot = InstallPaths.DefaultStagingRoot(root),
                    SizeOnly = SizeOnly,
                },
                Adapt(progress),
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
            throw new InstallException(result.Error ?? $"The repair of '{appCode}' did not complete.");

        _telemetry?.Event("game_repair_complete", new Dictionary<string, string>
        {
            ["app_code"] = appCode,
            ["downloaded"] = result.FilesDownloaded.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
    }

    private static InstallVerification Reconstruct(GameManifest manifest, IntegrityReport report)
    {
        var missing = new List<ManifestFile>(report.Missing.Count);
        foreach (var path in report.Missing)
        {
            if (manifest.Find(path) is { } entry) missing.Add(entry);
        }

        var mismatched = new List<FileMismatch>(report.Corrupt.Count);
        foreach (var path in report.Corrupt)
        {
            if (manifest.Find(path) is { } entry)
                mismatched.Add(new FileMismatch(entry, MismatchKind.Hash, -1, null));
        }

        return new InstallVerification
        {
            Missing = missing,
            Mismatched = mismatched,
            FilesChecked = report.FilesChecked,
        };
    }

    private static IntegrityReport Project(string appCode, InstallVerification report) => new()
    {
        AppCode = appCode,
        FilesChecked = report.FilesChecked,
        Missing = [.. report.Missing.Select(f => f.Path)],
        Corrupt = [.. report.Mismatched.Select(m => m.Entry.Path)],
        RepairSize = report.Damaged.Sum(f => f.Size),
    };

    private static InstallProgressAdapter? Adapt(IProgress<DownloadState>? progress) =>
        progress is null ? null : new InstallProgressAdapter(progress);

    private string? ResolveRoot(string appCode, InstalledGame? installation)
    {
        if (installation?.InstallPath is { Length: > 0 } recorded) return Path.GetFullPath(recorded);

        var game = _selection?.CurrentGame?.AppCode == appCode ? _selection.CurrentGame! : new Game { AppCode = appCode };
        return InstallLocations.Resolve(game, _registry, _settings);
    }

    private async Task<GameManifest> LoadManifestAsync(
        string appCode, string root, string? installedVersion, CancellationToken ct)
    {
        var recorded = await new InstallStateStore(root).LoadAsync(ct).ConfigureAwait(false);
        if (recorded?.Pending is not null)
            throw new InstallException("The previous install operation must be recovered before verifying game files.");

        var versionToCheck = installedVersion ?? recorded?.Version;
        var version = await _content.GetLatestAsync(appCode, ct).ConfigureAwait(false);
        var remote = version is not null && version.Version == versionToCheck
            ? await _content.GetManifestAsync(version, ct).ConfigureAwait(false)
            : null;
        if (remote is null && await GameInstaller.LoadInstalledManifestAsync(root, ct).ConfigureAwait(false) is { } local)
            return local;
        if (remote is not { Count: > 0, Rejected.Count: 0 })
            throw new InstallException($"No usable manifest is available for '{appCode}'.");

        return remote.SourceFile is { } source
            ? new GameManifest(
                [.. remote.Files.Where(file => !string.Equals(file.Path, source.Path, StringComparison.OrdinalIgnoreCase)),
                    source],
                remote.Rejected,
                source)
            {
                OfficialBytes = remote.OfficialBytes,
            }
            : remote;
    }

    private async Task<GameVersionInfo> GetMatchingBuildAsync(
        string appCode, string? installedVersion, CancellationToken ct)
    {
        var version = await _content.GetLatestAsync(appCode, ct).ConfigureAwait(false);
        // 新版本的文件和哈希不能用来判定或修复旧版本的文件。
        return version is not null && installedVersion is not null &&
               string.Equals(version.Version, installedVersion, StringComparison.Ordinal)
            ? version
            : throw new InstallException($"No matching build is available for '{appCode}' {installedVersion}.");
    }

    private sealed class InstallProgressAdapter(IProgress<DownloadState> sink) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => sink.Report(value.ToDownloadState());
    }
}
