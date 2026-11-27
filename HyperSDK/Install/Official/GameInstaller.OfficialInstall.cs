using System.Diagnostics;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperSDK.Install;

public sealed partial class GameInstaller
{
    private async Task<InstallResult> InstallOfficialArchiveAsync(
        InstallRequest request, string root, string cacheId, IReadOnlyList<PackageEntry> packages,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        using var heldLock = InstallLock.TryAcquire(root) ?? throw new InstallLockedException(root);
        var started = Stopwatch.GetTimestamp();
        if (!request.AllowNonEmptyTarget && !IsEffectivelyEmpty(root))
            throw new InstallException($"'{root}' already contains files.");

        var download = ResolveOfficialStage(root, cacheId, "download");
        var decompress = ResolveOfficialStage(root, cacheId, "decompress");
        var parts = OfficialSdkTransfer.FullInstallParts(packages, request.FileUrlPrefix);
        var versionId = OfficialSdkTransfer.VersionId(null, request.Version);
        var pump = new ProgressPump(this, progress, InstallOperation.Install, _options.ProgressInterval);
        var cached = await VerifyOfficialVolumesAsync([download, decompress], parts, pump, ct).ConfigureAwait(false);
        var missing = parts.Where(part => !cached.ContainsKey(part.FileName)).ToArray();
        var resumable = await OfficialSdkTransfer.ReadProgressAsync(download, versionId, missing, ct).ConfigureAwait(false);
        Preflight(decompress, root,
            Math.Max(0, FullInstallPayloadBytes(request.Manifest, packages, request.TotalBytes) -
                        parts.Where(part => cached.ContainsKey(part.FileName)).Sum(static part => part.Size) -
                        (resumable?.Progress?.Value ?? 0)),
            includeMargin: request.TotalBytes <= 0);

        var (volumes, transferred, bytes) = await DownloadOfficialVolumesAsync(
            parts, missing, cached, download, decompress, versionId, pump, ct).ConfigureAwait(false);
        var archiveGroups = GroupArchiveVolumes([.. packages.Select((package, index) => new StagedPackage(package, volumes[index]))])
            .Select(group => (IReadOnlyList<string>)[.. group.Select(static package => package.StagedPath)]).ToArray();
        var extracted = await ExtractOfficialArchivesAsync(archiveGroups, decompress, pump, ct).ConfigureAwait(false);

        Dictionary<string, string> staged = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var file in request.Manifest.Files)
        {
            if (Candidate(decompress, file.Path, file.Size) is { } path) staged.Add(file.Path, path);
        }
        var files = request.Manifest.Files.Where(static file => !IsInstallMetadata(file.Path)).ToArray();
        pump.Begin(DownloadPhase.Copy, files.Length);
        var placed = await CopyOfficialFilesAsync(staged, files, request.Manifest, root, pump, ct).ConfigureAwait(false);
        var damaged = await VerifyOfficialInstalledFilesAsync(files, root, pump, ct).ConfigureAwait(false);
        var (extraFiles, extraBytes) = await DownloadOfficialRepairFilesAsync(
            damaged, request.FileUrlPrefix, decompress, root, pump, ct).ConfigureAwait(false);

        var packageFiles = ResolveOfficialPath(decompress, "package_files");
        if (OfficialStaging.IsPlain(packageFiles, 0))
            await CopyOfficialFileAsync(packageFiles, FinalPathFor(root, "package_files"), ct).ConfigureAwait(false);
        var gameFiles = ResolveOfficialPath(decompress, InstallPaths.InstalledManifestFileName);
        if (request.Manifest.OfficialBytes.IsEmpty && OfficialStaging.IsPlain(gameFiles, 0))
            await CopyOfficialFileAsync(gameFiles, InstallPaths.InstalledManifestFile(root), ct).ConfigureAwait(false);
        await PublishGameManifestAsync(root, request.Manifest, ct).ConfigureAwait(false);
        var config = ResolveOfficialPath(decompress, GameConfigReader.FileName);
        if (request.Manifest.Find(GameConfigReader.FileName) is { } target &&
            !await MatchesAsync(config, target, sizeOnly: false, ct).ConfigureAwait(false))
        {
            extraBytes += await DownloadOfficialFileAsync(UrlOf(request.FileUrlPrefix, target.Path),
                config, target.Size, target.Md5, null, ct, allowResume: false).ConfigureAwait(false);
            extraFiles++;
        }
        if (DurableFile.Exists(config))
        {
            await RequireOfficialTargetConfigAsync(config, request.Version, ct).ConfigureAwait(false);
            await DurableFile.ReplaceAsync(config, FinalPathFor(root, GameConfigReader.FileName), ct)
                .ConfigureAwait(false);
            placed++;
        }
        DurableFile.TryDeleteDirectory(download);
        DurableFile.TryDeleteDirectory(decompress);
        return new InstallResult
        {
            Operation = InstallOperation.Install, Status = InstallStatus.Completed, Version = request.Version,
            FilesDownloaded = transferred + extraFiles, FilesPlaced = placed + extraFiles, FilesExtracted = extracted,
            BytesTransferred = bytes + extraBytes, Duration = Stopwatch.GetElapsedTime(started),
        };
    }

    private async Task<InstallResult> RepairOfficialAsync(
        RepairRequest request, string root, GameConfigIni source, string cacheId,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        using var heldLock = InstallLock.TryAcquire(root) ?? throw new InstallLockedException(root);
        var started = Stopwatch.GetTimestamp();
        if (request.InstalledVersion is { } expected && source.Version != expected)
            throw new InstallException("The installed game version changed after verification.");

        var report = request.Verification ?? await VerifyAsync(
            new VerifyRequest { InstallRoot = root, Manifest = request.Manifest, SizeOnly = request.SizeOnly },
            progress, ct).ConfigureAwait(false);
        var directory = ResolveOfficialStage(root, cacheId, "tmp");
        Preflight(directory, root, report.Damaged.Sum(static file => file.Size));
        if (source != await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false))
            throw new InstallException("The installation changed after verification.");

        var pump = new ProgressPump(this, progress, InstallOperation.Repair, _options.ProgressInterval);
        var (files, bytes) = await DownloadOfficialRepairFilesAsync(
            report.Damaged, request.FileUrlPrefix, directory, root, pump, ct).ConfigureAwait(false);
        if (files != 0)
            await PublishGameManifestAsync(root, request.Manifest, ct).ConfigureAwait(false);
        return new InstallResult
        {
            Operation = InstallOperation.Repair, Status = InstallStatus.Completed, Version = source.Version,
            FilesDownloaded = files, FilesPlaced = files, Verification = report, BytesTransferred = bytes,
            Duration = Stopwatch.GetElapsedTime(started),
        };
    }

    private async Task<(int Files, long Bytes)> DownloadOfficialRepairFilesAsync(
        IReadOnlyList<ManifestFile> files, Uri urlPrefix, string temporaryRoot, string installRoot,
        ProgressPump pump, CancellationToken ct)
    {
        if (files.Count == 0) return (0, 0);
        long bytes = 0;
        pump.Begin(DownloadPhase.Download, files.Sum(static file => file.Size));
        await Parallel.ForEachAsync(files, OfficialDownloadParallelism(ct), async (file, token) =>
        {
            if (InstallPaths.IsBookkeeping(file.Path)) throw new InstallException("The repair contains a launcher cache path.");
            var path = ResolveOfficialPath(temporaryRoot, file.Path);
            var downloaded = await DownloadOfficialFileAsync(UrlOf(urlPrefix, file.Path), path,
                file.Size, file.Md5, pump.ByteSink(file.Path), token).ConfigureAwait(false);
            await DurableFile.ReplaceAsync(path, FinalPathFor(installRoot, file.Path), token).ConfigureAwait(false);
            Interlocked.Add(ref bytes, downloaded);
        }).ConfigureAwait(false);
        pump.Complete();
        return (files.Count, bytes);
    }

    private static bool IsInstallMetadata(string path) =>
        path.Equals(GameConfigReader.FileName, StringComparison.OrdinalIgnoreCase) ||
        path.Equals(InstallPaths.InstalledManifestFileName, StringComparison.OrdinalIgnoreCase);

    private static string ResolveOfficialStage(string root, string cacheId, string stage) =>
        OfficialStaging.ResolveDirectory(root, cacheId, stage) ??
        throw new InstallException($"The official {stage} directory is unavailable.");

    private static async Task RequireOfficialTargetConfigAsync(string path, string version, CancellationToken ct)
    {
        await using var stream = DurableFile.OpenRead(path);
        if (stream.Length is <= 0 or > 256 * 1024)
            throw new InstallException("The updated config.ini has an invalid size.");
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (GameConfigReader.Parse(bytes)?.Version != version)
            throw new InstallException("The updated config.ini does not match the target version.");
    }
}
