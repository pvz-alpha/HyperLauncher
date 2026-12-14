using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Platform;

namespace HyperSDK.Install;

public sealed partial class GameInstaller
{
    private async Task<InstallResult> UpdateOfficialAsync(
        UpdateRequest request, string root, long started, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var package = request.OfficialPatch!;
        if (package.TargetVersion != request.TargetVersion)
            throw new InstallException("The official patch target version does not match the update request.");

        var source = await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false);
        if (source?.Version != package.SourceVersion ||
            request.ExpectedSourceConfig is { } expected && source != expected ||
            request.OfficialCacheId is { } expectedCache && source.Uuid != expectedCache ||
            source.Uuid is not { } cacheId)
            throw new InstallException("The installed version or channel does not match the official patch.");

        RequireCleanManifest(request.TargetManifest);
        var download = ResolveOfficialStage(root, cacheId, "download");
        var decompress = ResolveOfficialStage(root, cacheId, "decompress");
        var preload = OfficialStaging.FindDirectory(root, cacheId, "preload");
        var patched = ResolveOfficialPath(decompress, "patch_tmp");
        var patchPath = ResolveOfficialPath(decompress, "patch.json");
        var verifyPath = ResolveOfficialPath(decompress, "verify_files");
        var versionId = OfficialSdkTransfer.VersionId(package.SourceVersion, package.TargetVersion);
        var state = new OfficialUpdateState(root, cacheId, package.TargetVersion);
        var pump = new ProgressPump(this, progress, InstallOperation.Update, _options.ProgressInterval);

        if (package.PatchInfo is not { } patchInfo || package.VerifyFiles is not { } verifyInfo)
            throw new InstallException("The official patch metadata is incomplete.");

        // 保留已完成的差分输出。复制中断后旧文件可能已更换，继续使用相同版本的 patch_tmp。
        var previous = await state.ReadAsync(ct).ConfigureAwait(false);
        var resumePatch = previous is ({ Step: OfficialUpdateStep.Verification } or
            { Step: OfficialUpdateStep.Patch, Status: OfficialUpdateStatus.Finished }) &&
            await MatchesOfficialAsync(patchPath, patchInfo.Size, patchInfo.Md5, ct).ConfigureAwait(false);
        var filesDownloaded = 0;
        long bytesTransferred = 0;
        var extracted = 0;
        if (!resumePatch)
        {
            var regularSize = package.Parts.Count == 0 && package.RegularPackage is { IsSizeAuthoritative: false } regular &&
                              _downloader is IFileSizeProbe sizeProbe
                ? await sizeProbe.TryGetSizeAsync(regular.Url, ct).ConfigureAwait(false) : null;
            var parts = package.ArchiveParts(regularSize);
            if (parts.Count == 0 || parts.Any(static part => part.Size < 0))
                throw new InstallException("The official update has no usable patch archive.");

            var cached = await VerifyOfficialVolumesAsync([download, decompress, preload], parts, pump, ct)
                .ConfigureAwait(false);
            var missing = parts.Where(part => !cached.ContainsKey(part.FileName)).ToArray();
            var resumable = await OfficialSdkTransfer.ReadProgressAsync(download, versionId, missing, ct).ConfigureAwait(false);
            Preflight(decompress, root, OfficialPayloadBytes(package,
                Math.Max(0, missing.Sum(static part => part.Size) - (resumable?.Progress?.Value ?? 0))));

            var (volumes, transferred, bytes) = await DownloadOfficialVolumesAsync(
                parts, missing, cached, download, decompress, versionId, pump, ct).ConfigureAwait(false);
            filesDownloaded += transferred;
            bytesTransferred += bytes;
            Fault(InstallFaultPoint.DownloadComplete, root);
            // 清掉上次解压出的内容，保留 decompress 内的分卷。
            ClearOfficialExtraction(decompress);
            extracted = await ExtractOfficialArchiveAsync(volumes, package.Password, decompress, pump, ct)
                .ConfigureAwait(false);
        }

        // 对应官方 1.7.3 CGameConfigFilesChecker：按 MD5 检查、.part→_dl_tmp 顺序下载（含重试）并整组替换/逆序回滚。
        List<OfficialConfigFileSpec> prePatchConfigs = [];
        if (!resumePatch)
        {
            prePatchConfigs.Add(new OfficialConfigFileSpec
            {
                Type = OfficialConfigFileType.PatchJsonFile,
                TargetPath = patchPath,
                DownloadUrl = patchInfo.Url,
                ServerMd5 = patchInfo.Md5,
            });
        }

        prePatchConfigs.Add(new OfficialConfigFileSpec
        {
            Type = OfficialConfigFileType.VerifyFiles,
            TargetPath = verifyPath,
            DownloadUrl = verifyInfo.Url,
            ServerMd5 = verifyInfo.Md5,
        });

        var prePatchConfigResult = await OfficialConfigFilesChecker.EnsureConfigFilesAsync(
            prePatchConfigs, _downloader, ct, OfficialConfigFileOps).ConfigureAwait(false);
        filesDownloaded += prePatchConfigResult.DownloadedFiles;
        bytesTransferred += prePatchConfigResult.DownloadedBytes;
        if (!await MatchesOfficialAsync(patchPath, patchInfo.Size, patchInfo.Md5, ct).ConfigureAwait(false))
            throw new InstallException("The official patch.json failed verification after download.");
        if (!await MatchesOfficialAsync(verifyPath, verifyInfo.Size, verifyInfo.Md5, ct).ConfigureAwait(false))
            throw new InstallException("The official verify_files failed verification after download.");
        var patchManifest = await ReadOfficialPatchManifestAsync(patchPath, package, ct).ConfigureAwait(false);
        var verifyManifest = await ReadOfficialVerifyManifestAsync(verifyPath, ct).ConfigureAwait(false);
        if (verifyManifest.Count == 0 || verifyManifest.Rejected.Count != 0 ||
            verifyManifest.Files.Any(static file => !file.HasHash))
            throw new InstallException("The official verify_files manifest has no usable file list.");
        Fault(InstallFaultPoint.CheckComplete, root);

        var configEntry = request.TargetManifest.Find(GameConfigReader.FileName) ?? verifyManifest.Find(GameConfigReader.FileName);
        var required = verifyManifest.Files
            .Where(static file => !file.Path.Equals(GameConfigReader.FileName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // 归档解压只报一次。差分与文件替换共用后续的安装进度。
        pump.Begin(DownloadPhase.Copy, patchManifest.Files.Count + required.Length);
        if (!resumePatch)
            await state.WriteAsync(OfficialUpdateStep.Patch, OfficialUpdateStatus.Started, ct).ConfigureAwait(false);
        var (staged, patchedCount) = await PrepareOfficialFilesAsync(
            request, patchManifest, verifyManifest, root, decompress, patched, resumePatch, pump, ct)
            .ConfigureAwait(false);
        if (!resumePatch)
            await state.WriteAsync(OfficialUpdateStep.Patch, OfficialUpdateStatus.Finished, ct).ConfigureAwait(false);
        Fault(InstallFaultPoint.DecompressComplete, root);

        var removals = ReadOfficialRemovals(decompress, request.TargetManifest, staged.Keys);
        if (source != await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false))
            throw new InstallException("The installation changed while preparing the official update.");

        var placed = await CopyOfficialFilesAsync(staged, required, request.TargetManifest, root, pump, ct).ConfigureAwait(false);
        await state.WriteAsync(OfficialUpdateStep.Verification, OfficialUpdateStatus.Started, ct).ConfigureAwait(false);
        var repair = await VerifyOfficialInstalledFilesAsync(required, root, pump, ct).ConfigureAwait(false);
        if (repair.Length > 0)
            Trace.WriteLine($"[official-update] full-file repair: {repair.Length} files, {repair.Sum(static file => file.Size)} bytes.");
        // 检查本次校验清单后，仅修复缺失或损坏的文件。
        var (repairFiles, repairBytes) = await DownloadOfficialRepairFilesAsync(
            repair, request.FileUrlPrefix, ResolveOfficialStage(root, cacheId, "tmp"), root, pump, ct)
            .ConfigureAwait(false);
        filesDownloaded += repairFiles;
        bytesTransferred += repairBytes;
        await state.WriteAsync(OfficialUpdateStep.Verification, OfficialUpdateStatus.Finished, ct).ConfigureAwait(false);

        string? targetConfig = null;
        if (configEntry is not null)
        {
            if (!staged.TryGetValue(configEntry.Path, out targetConfig) ||
                !await MatchesAsync(targetConfig, configEntry, sizeOnly: false, ct).ConfigureAwait(false))
            {
                targetConfig = ResolveOfficialPath(decompress, "vfs_files/files/" + configEntry.Path);
                bytesTransferred += await DownloadOfficialFileAsync(UrlOf(request.FileUrlPrefix, configEntry.Path),
                    targetConfig, configEntry.Size, configEntry.Md5, null, ct).ConfigureAwait(false);
                filesDownloaded++;
            }
        }
        else
        {
            // 少数归档直接在根目录携带配置，文件清单只列游戏数据。
            var rootConfig = ResolveOfficialPath(decompress, GameConfigReader.FileName);
            var packedConfig = ResolveOfficialPath(decompress, "vfs_files/files/" + GameConfigReader.FileName);
            targetConfig = OfficialStaging.IsPlain(packedConfig, 0) ? packedConfig :
                OfficialStaging.IsPlain(rootConfig, 0) ? rootConfig : null;
        }
        if (targetConfig is not null)
            await RequireOfficialTargetConfigAsync(targetConfig, request.TargetVersion, ct).ConfigureAwait(false);
        else if (!request.TargetManifest.OfficialBytes.IsEmpty)
            throw new InstallException("The official update did not provide a target config.ini.");

        Fault(InstallFaultPoint.BeforeCommit, root);
        var removed = 0;
        foreach (var relative in removals)
        {
            ct.ThrowIfCancellationRequested();
            if (DurableFile.TryDelete(FinalPathFor(root, relative))) removed++;
        }
        await PublishGameManifestAsync(root, request.TargetManifest, ct).ConfigureAwait(false);
        await DurableFile.ReplaceAsync(verifyPath, FinalPathFor(root, "verify_files"), ct).ConfigureAwait(false);
        if (targetConfig is not null)
        {
            // 完成版本最后生效。复制中断时仍能按旧版本请求正式计划。
            await DurableFile.ReplaceAsync(targetConfig, FinalPathFor(root, GameConfigReader.FileName), ct)
                .ConfigureAwait(false);
            placed++;
        }
        state.Clear();
        foreach (var directory in new[] { download, decompress, preload })
        {
            if (directory is not null) DurableFile.TryDeleteDirectory(directory);
        }

        return new InstallResult
        {
            Operation = InstallOperation.Update,
            Status = InstallStatus.Completed,
            Version = request.TargetVersion,
            FilesDownloaded = filesDownloaded,
            FilesPatched = patchedCount,
            FilesPlaced = placed + repairFiles,
            FilesRemoved = removed,
            FilesSkipped = Math.Max(0, required.Length + (configEntry is null ? 0 : 1) - placed - repair.Length),
            FilesExtracted = extracted,
            BytesTransferred = bytesTransferred,
            Duration = Stopwatch.GetElapsedTime(started),
        };
    }

    private static void ClearOfficialExtraction(string directory)
    {
        foreach (var relative in new[] { "vfs_files", "patch_tmp" })
        {
            var path = ResolveOfficialPath(directory, relative);
            if (DurableFile.DirectoryExists(path) && !DurableFile.TryDeleteDirectory(path))
                throw new InstallException("The previous official patch output could not be removed.");
        }
        foreach (var relative in new[] { "patch.json", "delete_files.txt", GameConfigReader.FileName })
        {
            var path = ResolveOfficialPath(directory, relative);
            if (DurableFile.Exists(path) && !DurableFile.TryDelete(path))
                throw new InstallException("The previous official patch metadata could not be removed.");
        }
    }

    /// <summary>待下载归档、patch.json、verify_files 与解压后大小，不含磁盘预检余量。</summary>
    private static long OfficialPayloadBytes(
        OfficialPatchPackage package, long archiveBytesToDownload) =>
        checked(archiveBytesToDownload +
                (package.PatchInfo?.Size ?? 0) +
                (package.VerifyFiles?.Size ?? 0) +
                Math.Max(0, package.ExpandedSize));

    /// <summary>
    /// 更新确认框按整套可接管的预下载卷估算，开始更新时校验 MD5。
    /// </summary>
    public static UpdateEstimate EstimateOfficialUpdate(
        string appCode,
        OfficialPatchPackage package,
        string installRoot,
        string stagingRoot,
        long? probedRegularSize,
        string? officialPreload = null)
    {
        ArgumentNullException.ThrowIfNull(package);

        var preDownloaded = officialPreload is not null &&
                            OfficialStaging.HasCompleteVolumes(officialPreload, package.ArchiveParts(probedRegularSize));
        var archiveBytes = OfficialArchiveBytes(package, probedRegularSize);
        var requiredPayload = OfficialPayloadBytes(package, preDownloaded ? 0 : archiveBytes);
        var (required, available) = Requirement(stagingRoot, installRoot, requiredPayload);
        return new UpdateEstimate
        {
            AppCode = appCode,
            TargetVersion = package.TargetVersion,
            HasPatchInfo = true,
            IsMechanicalDisk = StorageMedia.GetKind(installRoot) == StorageMediaKind.Rotational,
            PatchBytes = archiveBytes,
            PreDownloadedBytes = preDownloaded ? archiveBytes : 0,
            RequiredBytes = required,
            PayloadBytes = requiredPayload,
            AvailableBytes = available,
        };
    }

    /// <summary>为不走官方补丁的清单更新估算：补丁大小即需要下载的文件总量。</summary>
    public static UpdateEstimate EstimateManifestUpdate(
        string appCode, string? targetVersion, string installRoot, string stagingRoot, long downloadBytes)
    {
        var (required, available) = Requirement(stagingRoot, installRoot, Math.Max(0, downloadBytes));
        return new UpdateEstimate
        {
            AppCode = appCode,
            TargetVersion = targetVersion,
            HasPatchInfo = false,
            IsMechanicalDisk = StorageMedia.GetKind(installRoot) == StorageMediaKind.Rotational,
            PatchBytes = Math.Max(0, downloadBytes),
            RequiredBytes = required,
            AvailableBytes = available,
        };
    }

    /// <summary>与 <see cref="Preflight"/> 相同的空间计划；暂存与安装目录不在同一卷时显示不足或最紧张的那一卷。</summary>
    private static (long Required, long Available) Requirement(string staging, string root, long payload)
    {
        var plan = DiskSpace.Plan(staging, root, payload);
        var volume = plan.Volumes.FirstOrDefault(static v => !v.IsSufficient) ?? plan.Volumes[^1];
        return (volume.Required, volume.Available);
    }

    private static long OfficialArchiveBytes(OfficialPatchPackage package, long? regularPackageSize) =>
        package.Parts.Count > 0
            ? package.Parts.Sum(static part => part.Size)
            : Math.Max(0, package.RegularPackage is { IsSizeAuthoritative: true } regular
                ? regular.Size : regularPackageSize ?? package.RegularPackage?.Size ?? 0);

    private static async Task<Dictionary<string, string>> VerifyOfficialVolumesAsync(
        string?[] directories, IReadOnlyList<OfficialArchivePart> parts, ProgressPump pump, CancellationToken ct)
    {
        Dictionary<string, string> paths = [with(StringComparer.OrdinalIgnoreCase)];
        var candidates = parts.Where(part =>
            directories.Any(directory =>
                OfficialStaging.FindFile(directory, part.FileName, part.Size, complete: true) is not null)).ToArray();
        if (candidates.Length == 0) return paths;
        pump.Begin(DownloadPhase.Check, candidates.Sum(static part => part.Size));
        foreach (var volume in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var progress = new CappedByteProgress(pump, volume.FileName, volume.Size);
            foreach (var directory in directories)
            {
                if (directory is null) continue;
                var path = await OfficialStaging.FindVerifiedVolumeAsync(directory, volume, progress, ct)
                    .ConfigureAwait(false);
                if (path is null) continue;
                paths.Add(volume.FileName, path);
                break;
            }
            progress.Complete();
        }

        pump.Complete();
        return paths;
    }

    private async Task<(string[] Volumes, int DownloadedFiles, long DownloadedBytes)> DownloadOfficialVolumesAsync(
        IReadOnlyList<OfficialArchivePart> parts,
        OfficialArchivePart[] missing,
        Dictionary<string, string> files,
        string download,
        string decompress,
        string versionId,
        ProgressPump pump,
        CancellationToken ct)
    {
        if (missing.Length == 0)
            return ([.. parts.Select(part => files[part.FileName])], 0, 0);

        var transfer = OfficialSdkTransfer.CanShare(missing)
            ? await OfficialSdkTransfer.OpenAsync(download, decompress, versionId, missing, ct).ConfigureAwait(false)
            : null;
        long transferred = 0;
        pump.Begin(DownloadPhase.Download, missing.Sum(static part => part.Size));
        try
        {
            var paths = new string[missing.Length];
            await Parallel.ForAsync(0, missing.Length, OfficialDownloadParallelism(ct), async (i, token) =>
            {
                var part = missing[i];
                var path = transfer?.PartialPath(i) ?? ResolveOfficialPath(decompress, part.FileName);
                var bytes = await DownloadOfficialFileAsync(part.Url, path, part.Size, part.Md5,
                    pump.ByteSink(part.FileName), token).ConfigureAwait(false);
                Interlocked.Add(ref transferred, bytes);
                paths[i] = path;
            }).ConfigureAwait(false);

            // 文件按响应中的顺序发布，官方续传记录只由当前任务提交一次。
            if (transfer is not null)
                paths = await transfer.PublishAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < missing.Length; i++) files.Add(missing[i].FileName, paths[i]);
        }
        catch (OperationCanceledException) when (transfer is not null)
        {
            await transfer.SavePausedAsync().ConfigureAwait(false);
            throw;
        }

        pump.Complete();
        return ([.. parts.Select(part => files[part.FileName])], missing.Length, transferred);
    }

    private ParallelOptions OfficialDownloadParallelism(CancellationToken ct) => new()
    {
        MaxDegreeOfParallelism = Math.Max(1, _options.DownloadConcurrency),
        CancellationToken = ct,
    };

    private async Task<long> DownloadOfficialFileAsync(
        Uri url, string path, long size, string? md5, IProgress<long>? progress, CancellationToken ct,
        bool allowResume = true)
    {
        var name = Path.GetFileName(path);
        var result = await _downloader.DownloadAsync(
            new FileDownloadRequest
            {
                Source = url,
                DestinationPath = path,
                ExpectedSize = size,
                ExpectedMd5 = md5,
                RelativePath = name,
                AllowResume = allowResume,
                UseDestinationAsPartial = true,
            }, progress, ct).ConfigureAwait(false);
        if (result.Size != size || md5 is { Length: 32 } &&
            !(result.Md5 is { } digest ? string.Equals(digest, md5, StringComparison.OrdinalIgnoreCase) :
                await MatchesOfficialAsync(path, size, md5, ct).ConfigureAwait(false)))
            throw new InstallException($"Official patch file '{name}' failed verification.");
        return result.Size;
    }

    private static async Task<OfficialPatchManifest> ReadOfficialPatchManifestAsync(
        string path, OfficialPatchPackage package, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(LongPath.Io(path), ct).ConfigureAwait(false);
        try
        {
            var manifest = JsonSerializer.Deserialize(bytes, InstallJsonContext.Default.OfficialPatchManifest)
                           ?? throw new InstallException("The official patch.json is empty.");
            if (!string.Equals(manifest.Version, package.TargetVersion, StringComparison.Ordinal))
                throw new InstallException("The official patch.json version does not match the target version.");
            if (manifest.Files is null || manifest.Files.Any(static file => file is null))
                throw new InstallException("The official patch.json has no usable file list.");
            return manifest;
        }
        catch (JsonException ex)
        {
            throw new InstallException("The official patch.json is invalid.", ex);
        }
    }

    private static async Task<GameManifest> ReadOfficialVerifyManifestAsync(string path, CancellationToken ct)
    {
        var cipher = await File.ReadAllBytesAsync(LongPath.Io(path), ct).ConfigureAwait(false);
        var plain = ManifestCrypto.TryDecrypt(cipher)
                    ?? throw new InstallException("The official verify_files payload could not be decrypted.");
        return ManifestParser.Parse(plain);
    }

    private static Task<int> ExtractOfficialArchiveAsync(
        IReadOnlyList<string> volumes, string? password, string extracted, ProgressPump pump, CancellationToken ct) =>
        ExtractOfficialArchivesAsync([volumes], extracted, pump, ct, password);

    private static async Task<int> ExtractOfficialArchivesAsync(
        IReadOnlyList<IReadOnlyList<string>> groups, string extracted, ProgressPump pump, CancellationToken ct,
        string? password = null)
    {
        var bytes = Math.Max(1, groups.Sum(ArchiveExtractor.UncompressedSize));
        pump.Begin(DownloadPhase.Decompress, bytes);
        var written = 0;
        foreach (var group in groups)
        {
            long last = 0;
            var adapter = new InlineProgress<ArchiveEntryProgress>(value =>
            {
                var delta = value.BytesWritten - last;
                last = value.BytesWritten;
                if (delta > 0) pump.Add(delta, value.EntryName);
            });
            var report = await ArchiveExtractor.ExtractOfficialAsync(group, password, extracted, adapter, ct)
                .ConfigureAwait(false);
            written += report.FilesWritten;
        }
        pump.Complete();
        return written;
    }

    private async Task<(Dictionary<string, string> Staged, int Patched)> PrepareOfficialFilesAsync(
        UpdateRequest request, OfficialPatchManifest patchManifest, GameManifest verifyManifest,
        string root, string extracted, string patched, bool reusePatch, ProgressPump pump, CancellationToken ct)
    {
        Dictionary<string, string> staged = [with(StringComparer.OrdinalIgnoreCase)];
        var packedFiles = ResolveOfficialPath(extracted, "vfs_files/files");
        FindExtracted(packedFiles);
        FindExtracted(extracted, "vfs_files", "patch_tmp");

        var patchedCount = 0;
        var failedPatches = 0;
        string? firstFailure = null;
        var outputs = new ConcurrentQueue<(string Target, string Path)>();
        var targets = patchManifest.Files.GroupBy(
            file => JoinOfficialPath(patchManifest.VfsBasePath, file.TargetPathPrefix, file.TargetPath),
            StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(targets, new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = OfficialPatchConcurrency(root, patched, patchManifest),
        }, async (candidates, token) =>
        {
            var target = candidates.Key;
            if (staged.ContainsKey(target) ||
                (verifyManifest.Find(target) ?? request.TargetManifest.Find(target)) is not { } expected)
            {
                pump.Add(candidates.Count(), target);
                return;
            }

            token.ThrowIfCancellationRequested();
            var output = ResolveOfficialPath(patched, target);
            if (reusePatch && Candidate(patched, target, expected.Size) is { } existing)
                outputs.Enqueue((target, existing));
            else
            {
                if (DurableFile.Exists(output) && !OfficialStaging.IsPlain(output, 0))
                    throw new InstallException("The patch output path is unsafe.");
                foreach (var file in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.LocalPath is { Length: > 0 } localPath &&
                        Candidate(extracted, localPath, expected.Size) is { } local)
                    {
                        outputs.Enqueue((target, local));
                        break;
                    }
                    if (await ApplyAsync(file, expected, target, output, token).ConfigureAwait(false))
                    {
                        outputs.Enqueue((target, output));
                        Interlocked.Increment(ref patchedCount);
                        break;
                    }
                }
            }
            pump.Add(candidates.Count(), target);
        }).ConfigureAwait(false);
        foreach (var (target, path) in outputs) staged.Add(target, path);
        if (failedPatches != 0)
            Trace.WriteLine($"[official-update] {failedPatches} patches could not be applied. First failure: {firstFailure}");
        return (staged, patchedCount);

        void FindExtracted(string directory, params string[] excludedRootDirectories)
        {
            foreach (var relative in EnumerateRelativeFiles(directory, excludedRootDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (!staged.ContainsKey(relative) &&
                    (verifyManifest.Find(relative) ?? request.TargetManifest.Find(relative)) is { } expected &&
                    Candidate(directory, relative, expected.Size) is { } path)
                    staged.Add(expected.Path, path);
            }
        }

        async Task<bool> ApplyAsync(OfficialPatchFile file, ManifestFile expected, string target, string output,
            CancellationToken token)
        {
            var lastFailure = "The expected base or patch payload is unavailable.";
            foreach (var step in file.Patches ?? [])
            {
                var baseRelative = JoinOfficialPath(patchManifest.VfsBasePath, step.BaseFilePathPrefix, step.BaseFile);
                var diffRelative = JoinOfficialPath("vfs_files/vfs_patch", step.PatchPathPrefix, step.PatchPath);
                if (Candidate(extracted, diffRelative, step.PatchSize) is not { } diffPath ||
                    !PathSafety.TryResolve(root, baseRelative, out var basePath, out _, out _) ||
                    DurableFile.LengthOf(basePath) != step.BaseSize)
                    continue;

                // 官方差分阶段检查输入大小，目标摘要统一在文件复制后校验。
                var descriptor = new PatchDescriptor
                {
                    RelativePath = target,
                    BasePath = basePath,
                    PatchPath = diffPath,
                    BaseMd5 = step.BaseMd5,
                    BaseSize = step.BaseSize,
                    TargetMd5 = expected.Md5,
                    TargetSize = expected.Size,
                    PatchSize = step.PatchSize,
                    DiffType = file.DiffType,
                    WriteToPatchDirectory = true,
                };
                var result = await _patchApplier.ApplyAsync(descriptor, output, null, token).ConfigureAwait(false);
                if (result is PatchApplied && DurableFile.LengthOf(output) == expected.Size) return true;
                lastFailure = result is PatchRejected rejected ? rejected.Reason : "Unexpected patch output size.";
                DurableFile.TryDelete(output);
            }
            Interlocked.Increment(ref failedPatches);
            Interlocked.CompareExchange(ref firstFailure, lastFailure, null);
            return false;
        }
    }

    private int OfficialPatchConcurrency(string root, string patched, OfficialPatchManifest manifest)
    {
        var requested = Math.Min(_options.PatchConcurrency, Environment.ProcessorCount);
        if (requested <= 1 || manifest.Files.Count <= 1 ||
            DiskSpace.SameVolume(root, Environment.SystemDirectory) ||
            !StorageMedia.IsSolidState(root) ||
            !DiskSpace.SameVolume(root, patched) && !StorageMedia.IsSolidState(patched))
            return 1;

        var largestBase = manifest.Files.SelectMany(static file => file.Patches ?? [])
            .Max(static patch => (long?)patch.BaseSize) ?? 0;
        // 本项目继续流式读写。最大基文件用于估计预算，压缩解码也预留内存。
        var workerBudget = 2 * Math.Clamp(largestBase, 32L << 20, 256L << 20);
        var memoryLimit = HardwareProbe.AvailablePhysicalMemory() / 2 / workerBudget;
        return (int)Math.Clamp(memoryLimit, 1L, requested);
    }

    private static string? Candidate(string root, string relative, long expectedSize) =>
        PathSafety.TryResolve(root, relative, out var path, out _, out _) &&
        OfficialStaging.IsPlain(path, 0) && DurableFile.LengthOf(path) == expectedSize ? path : null;

    private async Task<int> CopyOfficialFilesAsync(
        Dictionary<string, string> staged, IReadOnlyList<ManifestFile> required, GameManifest targetManifest, string root,
        ProgressPump pump, CancellationToken ct)
    {
        var placed = 0;
        var verifiedPaths = required.Select(static file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, source) in staged.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsInstallMetadata(relative)) continue;
            if (InstallPaths.IsBookkeeping(relative)) throw new InstallException("The update contains a launcher cache path.");
            if (!verifiedPaths.Contains(relative))
            {
                // 不在 verify_files 内的额外差分输出在复制前校验一次。
                var expected = targetManifest.Find(relative);
                if (expected is null || !await MatchesAsync(source, expected, sizeOnly: false, ct).ConfigureAwait(false))
                    continue;
            }
            await CopyOfficialFileAsync(source, FinalPathFor(root, relative), ct).ConfigureAwait(false);
            Fault(InstallFaultPoint.FilePlaced, relative);
            if (verifiedPaths.Contains(relative)) pump.Add(1, relative);
            placed++;
        }
        pump.Complete();
        return placed;
    }

    private static async Task CopyOfficialFileAsync(string source, string target, CancellationToken ct)
    {
        DurableFile.EnsureDirectory(Path.GetDirectoryName(target));
        ct.ThrowIfCancellationRequested();
        try
        {
            File.Copy(LongPath.Io(source), LongPath.Io(target), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
            File.Copy(LongPath.Io(source), LongPath.Io(target), overwrite: true);
        }
    }

    private async Task<ManifestFile[]> VerifyOfficialInstalledFilesAsync(
        ManifestFile[] manifest, string root, ProgressPump pump, CancellationToken ct)
    {
        pump.Begin(DownloadPhase.GameCompleteCheck, manifest.Length);
        var failed = new ConcurrentQueue<ManifestFile>();
        await Parallel.ForEachAsync(manifest, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, _options.HashConcurrency),
            CancellationToken = ct,
        }, async (file, token) =>
        {
            var path = FinalPathFor(root, file.Path);
            var hash = DurableFile.LengthOf(path) == file.Size
                ? await DurableFile.TryComputeMd5Async(path, pump.ByteSink(file.Path), token).ConfigureAwait(false)
                : null;
            if (!string.Equals(hash, file.Md5, StringComparison.OrdinalIgnoreCase))
                failed.Enqueue(file);
            pump.Add(1, file.Path);
        }).ConfigureAwait(false);
        pump.Complete();
        return [.. failed];
    }

    private static IReadOnlyList<string> ReadOfficialRemovals(
        string extractedRoot, GameManifest targetManifest, IEnumerable<string> replacements)
    {
        var path = Path.Combine(extractedRoot, "delete_files.txt");
        if (!DurableFile.Exists(path)) return [];

        var replaced = replacements.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(LongPath.Io(path), DurableFile.Utf8NoBom))
        {
            var candidate = line.Trim();
            if (candidate.Length == 0) continue;
            if (!PathSafety.TryNormalise(candidate, out var relative, out var reason) ||
                InstallPaths.IsBookkeeping(relative))
                throw new InstallException($"Unsafe delete_files.txt path '{candidate}' ({reason}).");
            if (targetManifest.Contains(relative))
                throw new InstallException(
                    $"delete_files.txt attempts to remove target-version file '{relative}'.");
            if (!replaced.Contains(relative)) removals.Add(relative);
        }

        return [.. removals.Order(StringComparer.OrdinalIgnoreCase)];
    }

    private static async Task<bool> MatchesOfficialAsync(
        string path, long size, string? md5, CancellationToken ct)
    {
        var actualSize = DurableFile.LengthOf(path);
        if (actualSize < 0 || size >= 0 && actualSize != size) return false;
        if (md5 is not { Length: 32 }) return true;
        var actual = await DurableFile.TryComputeMd5Async(path, null, ct).ConfigureAwait(false);
        return string.Equals(actual, md5, StringComparison.OrdinalIgnoreCase);
    }

    internal static string JoinOfficialPath(params string?[] parts)
    {
        var candidate = string.Join('/', parts
            .Where(static part => !string.IsNullOrWhiteSpace(part))
            .Select(static part => part!.Trim().Trim('/', '\\')));
        if (!PathSafety.TryNormalise(candidate, out var relative, out var reason))
            throw new InstallException($"Unsafe official patch path '{candidate}' ({reason}).");
        return relative;
    }

    private static string ResolveOfficialPath(string root, string relative)
    {
        if (!PathSafety.TryResolve(root, relative, out var full, out _, out var reason))
            throw new InstallException($"Unsafe official patch path '{relative}' ({reason}).");
        return full;
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class CappedByteProgress(ProgressPump pump, string file, long total) : IProgress<long>
    {
        private long _reported;

        public void Report(long value)
        {
            if (value <= 0) return;
            var accepted = Math.Min(value, Math.Max(0, total - _reported));
            if (accepted <= 0) return;
            _reported += accepted;
            pump.Add(accepted, file);
        }

        public void Complete()
        {
            var remaining = Math.Max(0, total - _reported);
            if (remaining > 0) pump.Add(remaining, file);
            _reported = total;
        }
    }
}
