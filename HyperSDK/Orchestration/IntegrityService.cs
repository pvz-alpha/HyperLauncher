using HyperSDK.Abstractions;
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
    private readonly BootstrapContext? _bootstrap;

    public IntegrityService(
        IGameRegistry registry,
        DownloadHost host,
        IGameContentResolver? content = null,
        IGameSelectionService? selection = null,
        ISettingsService? settings = null,
        ITelemetry? telemetry = null,
        BootstrapContext? bootstrap = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(host);

        _registry = registry;
        _host = host;
        _content = content ?? UnavailableContentResolver.Instance;
        _selection = selection;
        _settings = settings;
        _telemetry = telemetry;
        _bootstrap = bootstrap;
    }

    public bool SizeOnly { get; init; }

    public async Task<IntegrityReport> VerifyAsync(
        string uuid,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uuid);

        var root = ResolveRoot(uuid);
        if (root is null) return new IntegrityReport { Uuid = uuid };

        var manifest = await LoadManifestAsync(uuid, root, cancellationToken).ConfigureAwait(false);
        if (manifest is null || manifest.Count == 0) return new IntegrityReport { Uuid = uuid };

        var installer = new GameInstaller(new LocalFileDownloader(), null, _host.CreateInstallerOptions());

        var report = await installer
            .VerifyAsync(
                new VerifyRequest { InstallRoot = root, Manifest = manifest, SizeOnly = SizeOnly },
                Adapt(progress),
                cancellationToken)
            .ConfigureAwait(false);

        _telemetry?.Event("game_complete_check", new Dictionary<string, string>
        {
            ["uuid"] = uuid,
            ["checked"] = report.FilesChecked.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["damaged"] = report.Damaged.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

        return Project(uuid, report);
    }

    public async Task RepairAsync(
        string uuid,
        IntegrityReport report,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uuid);
        ArgumentNullException.ThrowIfNull(report);

        if (report.IsHealthy) return;

        var root = ResolveRoot(uuid)
                   ?? throw new InstallException($"'{uuid}' has no resolvable install directory.");

        if (InstallLocations.IsOfficialLauncherPath(root))
            throw new InstallException("Refusing to repair inside the official launcher's directory.");

        var manifest = await LoadManifestAsync(uuid, root, cancellationToken).ConfigureAwait(false)
                       ?? throw new InstallException($"No manifest is available for '{uuid}'.");

        var version = await _content.GetLatestAsync(uuid, cancellationToken).ConfigureAwait(false)
                      ?? throw new InstallException(
                          $"No content source is configured, so '{uuid}' cannot be repaired.");

        using var downloader = _host.CreateFileDownloader(InstallLocations.TransfersDirectory(root));
        var installer = new GameInstaller(downloader, null, _host.CreateInstallerOptions());

        var result = await installer
            .RepairAsync(
                new RepairRequest
                {
                    InstallRoot = root,
                    Manifest = manifest,
                    FileUrlPrefix = version.FileUrlPrefix,

                    Verification = Reconstruct(manifest, report),
                    StagingRoot = InstallPaths.DefaultStagingRoot(root),
                    SizeOnly = SizeOnly,
                },
                Adapt(progress),
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
            throw new InstallException(result.Error ?? $"The repair of '{uuid}' did not complete.");

        _telemetry?.Event("game_repair_complete", new Dictionary<string, string>
        {
            ["uuid"] = uuid,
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

    private static IntegrityReport Project(string uuid, InstallVerification report) => new()
    {
        Uuid = uuid,
        FilesChecked = report.FilesChecked,
        Missing = [.. report.Missing.Select(f => f.Path)],
        Corrupt = [.. report.Mismatched.Select(m => m.Entry.Path)],
        RepairSize = report.Damaged.Sum(f => f.Size),
    };

    private static IProgress<InstallProgress>? Adapt(IProgress<DownloadState>? progress) =>
        progress is null ? null : new InstallProgressAdapter(progress);

    private string? ResolveRoot(string uuid)
    {
        if (_registry.Find(uuid)?.InstallPath is { Length: > 0 } recorded) return Path.GetFullPath(recorded);

        var game = _selection?.CurrentGame?.Uuid == uuid ? _selection.CurrentGame! : new Game { Uuid = uuid };
        return InstallLocations.Resolve(game, _registry, _settings, _bootstrap);
    }

    private async Task<GameManifest?> LoadManifestAsync(string uuid, string root, CancellationToken ct)
    {
        var local = InstallPaths.InstalledManifestFile(root);
        if (DurableFile.Exists(local))
        {
            try
            {
                return await ManifestParser.ParseFileAsync(local, ct).ConfigureAwait(false);
            }
            catch (ManifestFormatException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        try
        {
            var version = await _content.GetLatestAsync(uuid, ct).ConfigureAwait(false);
            return version is null ? null : await _content.GetManifestAsync(version, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return null; }
    }

    private sealed class InstallProgressAdapter(IProgress<DownloadState> sink) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => sink.Report(value.ToDownloadState());
    }
}
