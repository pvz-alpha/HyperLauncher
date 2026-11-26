using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Orchestration;

namespace HyperSDK.Install;

/// <summary>在调用方指定的目录执行官方安装和更新流程。</summary>
public sealed class GameDeploymentService
{
    private readonly LiveGameContentResolver _versions;
    private readonly DownloadHost _downloads;
    private readonly IPatchApplier _patchApplier;

    public GameDeploymentService(
        LiveGameContentResolver versions, DownloadHost downloads, IPatchApplier? patchApplier = null)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(downloads);
        _versions = versions;
        _downloads = downloads;
        _patchApplier = patchApplier ?? new ManagedSingleStreamPatchApplier();
    }

    /// <summary>安装当前渠道的游戏，支持继续目标目录中已有的安装暂存。</summary>
    public async Task<InstallResult> InstallAsync(
        string appCode, string installPath, IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var root = ResolveRoot(appCode, installPath);
        var version = await _versions.GetInstallAsync(appCode, root, cancellationToken).ConfigureAwait(false)
                      ?? throw new InstallException($"No installation plan is available for '{appCode}'.");
        var manifest = await LoadManifestAsync(version, cancellationToken).ConfigureAwait(false);

        using var downloader = _downloads.CreateFileDownloader();
        var installer = new GameInstaller(downloader, _patchApplier, _downloads.CreateInstallerOptions());
        return await InstallVersionAsync(installer, appCode, root, version, manifest, allowNonEmptyTarget: false,
            progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>按目标目录的 config.ini 查询该安装的更新状态。</summary>
    public async Task<GameUpdateStatus> CheckUpdateAsync(
        string appCode, string installPath, CancellationToken cancellationToken = default)
    {
        var root = ResolveRoot(appCode, installPath);
        var source = await ReadInstallationAsync(appCode, root, cancellationToken).ConfigureAwait(false);
        var build = await _versions.GetUpdateBuildAsync(appCode, root, source, cancellationToken).ConfigureAwait(false);
        return build?.UpdateStatus ?? GameUpdateStatus.Unknown;
    }

    /// <summary>更新指定目录下的安装。已是最新版本时返回 null。</summary>
    public async Task<InstallResult?> UpdateAsync(
        string appCode, string installPath, IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var root = ResolveRoot(appCode, installPath);
        var source = await ReadInstallationAsync(appCode, root, cancellationToken).ConfigureAwait(false);
        var build = await _versions.GetUpdateBuildAsync(appCode, root, source, cancellationToken).ConfigureAwait(false);
        if (build?.UpdateStatus == GameUpdateStatus.Current) return null;
        if (build?.UpdateStatus != GameUpdateStatus.UpdateAvailable ||
            _versions.ToVersionInfo(build) is not { } version)
            throw new InstallException($"No update plan is available for '{appCode}' at version '{source.Version}'.");

        var manifest = await LoadManifestAsync(version, cancellationToken).ConfigureAwait(false);
        using var downloader = _downloads.CreateFileDownloader();
        var installer = new GameInstaller(downloader, _patchApplier, _downloads.CreateInstallerOptions());
        return await UpdateVersionAsync(installer, appCode, root, version, manifest, source, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static Task<InstallResult> InstallVersionAsync(
        GameInstaller installer, string appCode, string root, GameVersionInfo version, GameManifest manifest,
        bool allowNonEmptyTarget, IProgress<InstallProgress>? progress, CancellationToken cancellationToken) =>
        installer.InstallAsync(new InstallRequest
        {
            AppCode = appCode,
            InstallRoot = root,
            Manifest = manifest,
            Version = version.Version,
            OfficialCacheId = version.OfficialCacheId,
            Branch = version.Branch,
            FileUrlPrefix = version.FileUrlPrefix,
            Packages = version.Packages,
            TotalBytes = version.TotalBytes,
            AllowNonEmptyTarget = allowNonEmptyTarget,
        }, progress, cancellationToken);

    internal static Task<InstallResult> UpdateVersionAsync(
        GameInstaller installer, string appCode, string root, GameVersionInfo version, GameManifest manifest,
        GameConfigIni? source, IProgress<InstallProgress>? progress, CancellationToken cancellationToken) =>
        installer.UpdateAsync(new UpdateRequest
        {
            AppCode = appCode,
            InstallRoot = root,
            TargetManifest = manifest,
            TargetVersion = version.Version,
            ExpectedSourceConfig = source,
            FileUrlPrefix = version.FileUrlPrefix,
            PatchUrlPrefix = version.PatchUrlPrefix,
            Patches = version.Patches,
            // pkg.packs[] 是全新安装的整包分卷，更新使用 patch 或 files/ 清单。
            OfficialPatch = version.OfficialPatch,
            OfficialCacheId = version.OfficialCacheId,
            Branch = version.Branch,
        }, progress, cancellationToken);

    private async Task<GameManifest> LoadManifestAsync(GameVersionInfo version, CancellationToken cancellationToken) =>
        await _versions.GetManifestAsync(version, cancellationToken).ConfigureAwait(false)
        ?? throw new InstallException($"The file manifest for '{version.AppCode}' version '{version.Version}' is unavailable.");

    private static string ResolveRoot(string appCode, string installPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);
        return LongPath.Full(installPath);
    }

    private static async Task<GameConfigIni> ReadInstallationAsync(
        string appCode, string root, CancellationToken cancellationToken)
    {
        var config = await GameConfigReader.TryReadAsync(root, cancellationToken).ConfigureAwait(false);
        if (config?.Version is null || config.AppCode is null)
            throw new InstallException($"No readable game configuration was found in '{root}'.");

        var expected = KnownGames.ByIdentifier(appCode)?.AppCode ?? appCode.Trim();
        var actual = KnownGames.ByAppCode(config.AppCode)?.AppCode ?? config.AppCode;
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InstallException($"'{root}' contains a different game.");

        return config;
    }
}
