using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperSDK.Install;

public sealed partial class GameInstaller
{
    private async Task<InstallResult> UpdateOfficialAsync(
        UpdateRequest request,
        string root,
        string staging,
        InstallStateStore store,
        InstallStateDocument? state,
        long started,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        var package = request.OfficialPatch!;
        if (!string.Equals(package.TargetVersion, request.TargetVersion, StringComparison.Ordinal))
            throw new InstallException("The official patch target version does not match the update request.");
        var sourceConfig = await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false);
        if ((sourceConfig?.Version ?? state?.Version) is { } installedVersion && installedVersion != package.SourceVersion ||
            sourceConfig is not null && request.OfficialCacheId is { } expectedCache && sourceConfig.Uuid != expectedCache)
            throw new InstallException("The installed version or channel does not match the official patch.");

        RequireCleanManifest(request.TargetManifest);
        var pump = new ProgressPump(this, progress, InstallOperation.Update, _options.ProgressInterval);
        var cacheId = request.AppCode is { } appCode
            ? OfficialStaging.CacheIdFor(sourceConfig, appCode, package.SourceVersion) : null;
        var officialPreload = FindOfficialStage("preload");
        var officialDownload = FindOfficialStage("download");
        var officialDecompress = FindOfficialStage("decompress");
        var regularPackageSize = package.Parts.Count == 0 && package.RegularPackage is { IsSizeAuthoritative: false } regular &&
                                 _downloader is IFileSizeProbe sizeProbe
            ? await sizeProbe.TryGetSizeAsync(regular.Url, ct).ConfigureAwait(false) : null;
        var parts = package.ArchiveParts(regularPackageSize);
        if (parts.Count == 0) throw new InstallException("The official update has no usable patch archive.");
        var existing = OfficialStaging.SelectUpdateArchiveDirectory(officialDownload, officialPreload, parts);
        var cached = await VerifyOfficialVolumesAsync(existing, parts, pump, ct).ConfigureAwait(false);
        var archiveBytesToDownload = parts.Where(part => !cached.ContainsKey(part.FileName))
            .Sum(static part => Math.Max(0, part.Size));
        Preflight(staging, root, OfficialPayloadBytes(package, archiveBytesToDownload));

        var ownedDecompress = sourceConfig?.Uuid is { } uuid && request.AppCode is not null
            ? OfficialStaging.ResolveDirectory(root, uuid, $"decompress/{InstallPaths.StateDirectoryName}")
              ?? throw new InstallException("The official decompression workspace is unavailable.")
            : null;

        var pending = new PendingOperation
        {
            Operation = InstallOperation.Update,
            TargetVersion = request.TargetVersion,
            FromVersion = package.SourceVersion,
            Phase = DownloadPhase.Download,
            StartedAt = DateTimeOffset.UtcNow,
            ProcessId = Environment.ProcessId,
            StagingDirectory = staging,
            OwnsRoot = false,
            Journalled = true,
        };
        var baseline = (state ?? new InstallStateDocument()) with
        {
            InstallRoot = root,
            AppCode = sourceConfig?.AppCode ?? state?.AppCode ?? request.AppCode,
            Version = sourceConfig?.Version ?? state?.Version,
            Branch = request.Branch ?? state?.Branch,
            Pending = pending,
        };

        await store.SaveAsync(baseline, ct).ConfigureAwait(false);
        Fault(InstallFaultPoint.PendingWritten, root);
        var journal = InstallJournal.Create(root);
        await using var journalLifetime = journal.ConfigureAwait(false);

        try
        {
            var workspace = PrepareOfficialWorkspace(staging, ownedDecompress);
            var downloaded = await DownloadOfficialPayloadAsync(
                package, parts, cached, officialDownload, archiveBytesToDownload, workspace, pump, ct)
                .ConfigureAwait(false);
            Fault(InstallFaultPoint.DownloadComplete, root);

            var patchManifest = await ReadOfficialPatchManifestAsync(
                downloaded.PatchInfo, package, ct).ConfigureAwait(false);
            var verifyManifest = await ReadOfficialVerifyManifestAsync(
                downloaded.VerifyFiles, package, ct).ConfigureAwait(false);
            if (verifyManifest.Count == 0)
                throw new InstallException("The official verify_files manifest is empty.");
            if (verifyManifest.Rejected.Count != 0)
                throw new InstallException("The official verify_files manifest contains unsafe paths.");
            if (verifyManifest.Files.Any(static file => !file.HasHash))
                throw new InstallException("The official verify_files manifest contains files without a valid MD5.");
            Fault(InstallFaultPoint.CheckComplete, root);

            var extractedFiles = await ExtractOfficialArchiveAsync(downloaded.Volumes, package.ExpandedSize,
                package.Password, workspace.Extracted, pump, ct).ConfigureAwait(false);

            var staged = await PrepareOfficialFilesAsync(
                request, patchManifest, verifyManifest, root, workspace, officialDecompress, pump, ct).ConfigureAwait(false);
            var removals = ReadOfficialRemovals(
                workspace.Extracted, request.TargetManifest, staged.Keys);
            Fault(InstallFaultPoint.DecompressComplete, root);
            if (sourceConfig is not null &&
                sourceConfig != await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false))
                throw new InstallException("The installation changed while preparing the official update.");

            pump.Begin(DownloadPhase.Copy, staged.Count);
            foreach (var (relative, source) in staged.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                await journal.PlaceAsync(relative, source, ct).ConfigureAwait(false);
                Fault(InstallFaultPoint.FilePlaced, relative);
                pump.Add(1, relative);
            }
            pump.Complete();

            // 官方在完整文件和 patch_tmp 复制完成后按 verify_files 校验最终安装目录，
            // 该清单只包含本次 move/patch 目标，不等同于完整 game_files。
            await VerifyOfficialInstalledFilesAsync(verifyManifest, root, pump, ct).ConfigureAwait(false);

            pump.Begin(DownloadPhase.Copy, removals.Count);
            foreach (var relative in removals)
            {
                ct.ThrowIfCancellationRequested();
                await journal.RemoveAsync(relative, ct).ConfigureAwait(false);
                pump.Add(1, relative);
            }
            pump.Complete();

            Fault(InstallFaultPoint.BeforeCommit, root);
            await journal.PlaceAsync("verify_files", downloaded.VerifyFiles, ct).ConfigureAwait(false);
            await CommitAsync(
                store, baseline, journal, request.TargetManifest, request.TargetVersion, staging,
                InstallOperation.Update, ct).ConfigureAwait(false);
            if (existing is not null && existing == officialPreload)
                foreach (var volume in cached.Values) DurableFile.TryDelete(volume);
            if (ownedDecompress is not null) DurableFile.TryDeleteDirectory(ownedDecompress);

            return new InstallResult
            {
                Operation = InstallOperation.Update,
                Status = InstallStatus.Completed,
                Version = request.TargetVersion,
                FilesDownloaded = downloaded.DownloadedFiles,
                FilesPatched = staged.Values.Count(static path =>
                    path.Contains("official-patched", StringComparison.OrdinalIgnoreCase)),
                FilesPlaced = staged.Count,
                FilesRemoved = removals.Count,
                FilesSkipped = Math.Max(0, verifyManifest.Count - staged.Count),
                FilesExtracted = extractedFiles,
                BytesTransferred = downloaded.DownloadedBytes,
                Duration = Stopwatch.GetElapsedTime(started),
            };
        }
        catch (Exception ex)
        {
            await AbortAsync(store, baseline, journal, root, InstallOperation.Update, ex).ConfigureAwait(false);
            throw;
        }
        string? FindOfficialStage(string stage) => cacheId is null ? null : OfficialStaging.FindDirectory(root, cacheId, stage);
    }

    /// <summary>预检所需的工作区字节数：待下载归档、patch.json、verify_files 与解压后大小。更新确认框共用此公式。</summary>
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
            PatchBytes = archiveBytes,
            PreDownloadedBytes = preDownloaded ? archiveBytes : 0,
            RequiredBytes = required,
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
        string? directory, IReadOnlyList<OfficialArchivePart> parts, ProgressPump pump, CancellationToken ct)
    {
        Dictionary<string, string> paths = [with(StringComparer.OrdinalIgnoreCase)];
        if (directory is null) return paths;
        var candidates = parts.Where(part =>
            OfficialStaging.FindFile(directory, part.FileName, part.Size, complete: true) is not null).ToArray();
        if (candidates.Length == 0) return paths;
        pump.Begin(DownloadPhase.Check, candidates.Sum(static part => part.Size));
        foreach (var volume in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var progress = new CappedByteProgress(pump, volume.FileName, volume.Size);
            var path = await OfficialStaging.FindVerifiedVolumeAsync(directory, volume,
                progress, ct).ConfigureAwait(false);
            progress.Complete();
            if (path is not null) paths.Add(volume.FileName, path);
        }

        pump.Complete();
        return paths;
    }

    private static OfficialWorkspace PrepareOfficialWorkspace(string staging, string? ownedDecompress)
    {
        var root = Path.Combine(staging, "official-v2");
        var extracted = Path.Combine(ownedDecompress ?? root, "extracted");
        var patched = Path.Combine(ownedDecompress ?? root, "official-patched");
        if (DurableFile.DirectoryExists(extracted) && !DurableFile.TryDeleteDirectory(extracted))
            throw new InstallException("The previous official patch extraction directory could not be cleared.");
        if (DurableFile.DirectoryExists(patched) && !DurableFile.TryDeleteDirectory(patched))
            throw new InstallException("The previous official patch output directory could not be cleared.");

        var workspace = new OfficialWorkspace(
            Path.Combine(root, "archives"),
            Path.Combine(root, "metadata"),
            extracted,
            patched,
            InstallPaths.PayloadDirectory(staging));
        DurableFile.EnsureDirectory(workspace.Archives);
        DurableFile.EnsureDirectory(workspace.Metadata);
        DurableFile.EnsureDirectory(workspace.Extracted);
        DurableFile.EnsureDirectory(workspace.Patched);
        DurableFile.EnsureDirectory(workspace.Payload);
        return workspace;
    }

    private async Task<OfficialDownloads> DownloadOfficialPayloadAsync(
        OfficialPatchPackage package,
        IReadOnlyList<OfficialArchivePart> parts,
        IReadOnlyDictionary<string, string> cached,
        string? officialDownload,
        long archiveBytesToDownload,
        OfficialWorkspace workspace,
        ProgressPump pump,
        CancellationToken ct)
    {
        if (package.PatchInfo is not { } patchInfo || package.VerifyFiles is not { } verifyFiles)
            throw new InstallException("The official patch metadata is incomplete.");
        var total = checked(archiveBytesToDownload + patchInfo.Size + verifyFiles.Size);
        pump.Begin(DownloadPhase.Download, total);

        var volumes = new List<string>(parts.Count);
        long transferred = 0;
        var files = 0;
        var sdkPartials = cached.Count == parts.Count ? null
            : await OfficialStaging.ReadSdkPartialsAsync(officialDownload, ct).ConfigureAwait(false);
        foreach (var part in parts)
        {
            if (cached.TryGetValue(part.FileName, out var path))
            {
                volumes.Add(path);
                continue;
            }

            var destination = ResolveOfficialPath(workspace.Archives, part.FileName);
            var sdkPartial = OfficialStaging.FindPartial(officialDownload, sdkPartials, part.FileName, part.Size, part.Md5);
            await DownloadFileAsync(part.Url, destination, part.Size, part.Md5, sdkPartial).ConfigureAwait(false);
            volumes.Add(destination);
            if (part.Size < 0)
            {
                var actualSize = DurableFile.LengthOf(destination);
                if (actualSize < 0) throw new InstallException("The official patch archive disappeared.");
                total = checked(total + actualSize);
                pump.SetTotal(total);
            }
        }

        var patchPath = Path.Combine(workspace.Metadata, "patch.json");
        var verifyPath = Path.Combine(workspace.Metadata, "verify_files");
        await DownloadFileAsync(patchInfo.Url, patchPath, patchInfo.Size, patchInfo.Md5).ConfigureAwait(false);
        await DownloadFileAsync(verifyFiles.Url, verifyPath, verifyFiles.Size, verifyFiles.Md5).ConfigureAwait(false);
        pump.Complete();

        return new OfficialDownloads(volumes, patchPath, verifyPath, files, transferred);

        async Task DownloadFileAsync(Uri url, string destination, long expectedSize, string? md5, string? sdkPartial = null)
        {
            var name = Path.GetFileName(destination);
            if (await MatchesOfficialAsync(destination, expectedSize, md5, ct).ConfigureAwait(false))
            {
                pump.Add(expectedSize >= 0 ? expectedSize : DurableFile.LengthOf(destination), name);
                return;
            }

            var downloaded = await _downloader.DownloadAsync(
                new FileDownloadRequest
                {
                    Source = url,
                    DestinationPath = destination,
                    ExpectedSize = expectedSize,
                    ExpectedMd5 = md5,
                    RelativePath = name,
                    OfficialPartialPath = sdkPartial,
                }, pump.ByteSink(name), ct).ConfigureAwait(false);
            if (downloaded.Size < 0 || expectedSize >= 0 && downloaded.Size != expectedSize ||
                md5 is { Length: 32 } &&
                (downloaded.Md5 is { } actual
                    ? !string.Equals(actual, md5, StringComparison.OrdinalIgnoreCase)
                    : !await MatchesOfficialAsync(destination, expectedSize, md5, ct).ConfigureAwait(false)))
                throw new InstallException($"Official patch file '{name}' failed verification.");

            transferred += downloaded.Size;
            files++;
        }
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

    private static async Task<GameManifest> ReadOfficialVerifyManifestAsync(
        string path, OfficialPatchPackage package, CancellationToken ct)
    {
        var cipher = await File.ReadAllBytesAsync(LongPath.Io(path), ct).ConfigureAwait(false);
        if (!ManifestCrypto.Md5Matches(cipher, package.VerifyFiles?.Md5))
            throw new InstallException("The official verify_files hash changed after download.");

        var plain = ManifestCrypto.TryDecrypt(cipher)
                    ?? throw new InstallException("The official verify_files payload could not be decrypted.");
        return ManifestParser.Parse(plain);
    }

    private static async Task<int> ExtractOfficialArchiveAsync(
        IReadOnlyList<string> volumes,
        long expandedSize,
        string? password,
        string extracted,
        ProgressPump pump,
        CancellationToken ct)
    {
        pump.Begin(DownloadPhase.Decompress, Math.Max(1, expandedSize));
        long last = 0;
        var adapter = new InlineProgress<ArchiveEntryProgress>(value =>
        {
            var delta = value.BytesWritten - Interlocked.Exchange(ref last, value.BytesWritten);
            if (delta > 0) pump.Add(delta, value.EntryName);
        });
        ExtractionReport report;
        if (!string.IsNullOrWhiteSpace(password))
        {
            report = await ArchiveExtractor.ExtractWithPasswordAsync(
                volumes, password, extracted, ZipSlipPolicy.Fail, adapter, ct).ConfigureAwait(false);
        }
        else
        {
            report = await ArchiveExtractor.ExtractAsync(
                volumes, extracted, ZipSlipPolicy.Fail, adapter, ct).ConfigureAwait(false);
        }
        pump.Complete();
        return report.FilesWritten;
    }

    private async Task<Dictionary<string, string>> PrepareOfficialFilesAsync(
        UpdateRequest request,
        OfficialPatchManifest patchManifest,
        GameManifest verifyManifest,
        string installRoot,
        OfficialWorkspace workspace,
        string? officialDecompress,
        ProgressPump pump,
        CancellationToken ct)
    {
        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await CollectExtractedFilesAsync(
            request.TargetManifest, verifyManifest, workspace, staged, ct).ConfigureAwait(false);

        pump.Begin(
            DownloadPhase.Decompress,
            patchManifest.Files.Sum(static file => Math.Max(0, file.Size)));
    patchFiles:
        foreach (var file in patchManifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            var target = JoinOfficialPath(
                patchManifest.VfsBasePath, file.TargetPathPrefix, file.TargetPath);
            var expected = verifyManifest.Find(target) ?? request.TargetManifest.Find(target) ?? new ManifestFile
            {
                Path = target,
                Md5 = NormaliseOfficialMd5(file.Md5),
                Size = file.Size,
                Section = ManifestSection.Patch,
            };
            var patchProgress = new CappedByteProgress(pump, target, Math.Max(0, expected.Size));

            if (await TryCopyOfficialOutputAsync(officialDecompress, "patch_tmp/" + target, workspace.Patched,
                    expected, ct).ConfigureAwait(false) is { } copied)
            {
                staged[target] = copied;
                patchProgress.Complete();
                continue;
            }

            if (file.LocalPath is { Length: > 0 })
            {
                var local = ResolveOfficialPath(workspace.Extracted, file.LocalPath);
                if (await MatchesAsync(local, expected, sizeOnly: false, ct).ConfigureAwait(false))
                    staged[target] = local;
            }

            if (staged.ContainsKey(target))
            {
                patchProgress.Complete();
                continue;
            }

            foreach (var step in file.Patches ?? [])
            {
                var baseRelative = JoinOfficialPath(
                    patchManifest.VfsBasePath, step.BaseFilePathPrefix, step.BaseFile);
                var basePath = FinalPathFor(installRoot, baseRelative);
                if (!await MatchesOfficialAsync(basePath, step.BaseSize, step.BaseMd5, ct).ConfigureAwait(false))
                    continue;

                var diffRelative = JoinOfficialPath(
                    "vfs_files/vfs_patch", step.PatchPathPrefix, step.PatchPath);
                var diffPath = ResolveOfficialPath(workspace.Extracted, diffRelative);
                if (DurableFile.LengthOf(diffPath) != step.PatchSize) continue;

                var output = ResolveOfficialPath(workspace.Patched, target);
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
                };
                var result = await _patchApplier.ApplyAsync(
                    descriptor, output, patchProgress, ct).ConfigureAwait(false);
                if (result.Applied &&
                    await MatchesAsync(output, expected, sizeOnly: false, ct).ConfigureAwait(false))
                {
                    staged[target] = output;
                    patchProgress.Complete();
                    continue patchFiles;
                }

                DurableFile.TryDelete(output);
            }

            patchProgress.Complete();
        }
        pump.Complete();

        pump.Begin(DownloadPhase.Check, verifyManifest.TotalSize);
        var fallback = new List<ManifestFile>();
        var extraConfig = verifyManifest.Find(GameConfigReader.FileName) is null
            ? request.TargetManifest.Find(GameConfigReader.FileName)
            : null;
        var requiredFiles = extraConfig is null ? verifyManifest.Files : [.. verifyManifest.Files, extraConfig];
        foreach (var expected in requiredFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (staged.TryGetValue(expected.Path, out var source) &&
                await MatchesAsync(source, expected, sizeOnly: false, ct).ConfigureAwait(false))
            {
                pump.Add(expected.Size, expected.Path);
                continue;
            }

            var installed = FinalPathFor(installRoot, expected.Path);
            if (await MatchesAsync(installed, expected, sizeOnly: false, ct).ConfigureAwait(false))
            {
                staged.Remove(expected.Path);
                pump.Add(expected.Size, expected.Path);
                continue;
            }

            var copied = await TryCopyOfficialOutputAsync(officialDecompress, "vfs_files/files/" + expected.Path,
                workspace.Payload, expected, ct).ConfigureAwait(false);
            if (copied is not null) staged[expected.Path] = copied;
            else fallback.Add(expected);
            pump.Add(expected.Size, expected.Path);
        }
        pump.Complete();

        if (fallback.Count > 0)
        {
            pump.Begin(DownloadPhase.Download, fallback.Sum(static file => file.Size));
        }

        foreach (var expected in fallback)
        {
            ct.ThrowIfCancellationRequested();
            var destination = ResolveOfficialPath(workspace.Payload, expected.Path);
            await _downloader.DownloadAsync(
                new FileDownloadRequest
                {
                    Source = UrlOf(request.FileUrlPrefix, expected.Path),
                    DestinationPath = destination,
                    ExpectedSize = expected.Size,
                    ExpectedMd5 = expected.Md5,
                    AllowResume = true,
                    RelativePath = expected.Path,
                }, pump.ByteSink(expected.Path), ct).ConfigureAwait(false);
            if (!await MatchesAsync(destination, expected, sizeOnly: false, ct).ConfigureAwait(false))
                throw new InstallException($"The fallback file '{expected.Path}' failed verification.");
            staged[expected.Path] = destination;
        }

        if (fallback.Count > 0) pump.Complete();
        return staged;
    }

    private static async Task<string?> TryCopyOfficialOutputAsync(
        string? officialDirectory, string relativeSource, string ownedDirectory, ManifestFile expected, CancellationToken ct)
    {
        if (officialDirectory is null || !expected.HasHash ||
            !PathSafety.TryResolve(officialDirectory, relativeSource, out var source, out _, out _) ||
            !OfficialStaging.IsPlain(source, 0) || DurableFile.LengthOf(source) != expected.Size)
            return null;

        var destination = ResolveOfficialPath(ownedDirectory, expected.Path);
        if (await MatchesAsync(destination, expected, sizeOnly: false, ct).ConfigureAwait(false))
            return destination;

        var temporary = destination + ".importing-" + Guid.CreateVersion7().ToString("N");
        try
        {
            await DurableFile.CopyAsync(source, temporary, null, ct).ConfigureAwait(false);
            if (!await MatchesAsync(temporary, expected, sizeOnly: false, ct).ConfigureAwait(false))
                return null;

            await DurableFile.ReplaceAsync(temporary, destination, ct).ConfigureAwait(false);
            return destination;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { DurableFile.TryDelete(temporary); }
        return null;
    }

    private async Task VerifyOfficialInstalledFilesAsync(
        GameManifest verifyManifest,
        string installRoot,
        ProgressPump pump,
        CancellationToken ct)
    {
        pump.Begin(DownloadPhase.Check, verifyManifest.TotalSize);
        var failed = new ConcurrentQueue<string>();

        await Parallel.ForEachAsync(
            verifyManifest.Files,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, _options.HashConcurrency),
                CancellationToken = ct,
            },
            async (expected, token) =>
            {
                var installed = FinalPathFor(installRoot, expected.Path);
                if (!await MatchesAsync(installed, expected, sizeOnly: false, token).ConfigureAwait(false))
                    failed.Enqueue(expected.Path);

                pump.Add(expected.Size, expected.Path);
            }).ConfigureAwait(false);

        pump.Complete();
        if (!failed.IsEmpty)
        {
            var sample = string.Join(", ", failed.Take(5));
            throw new InstallException(
                $"The official post-copy verification failed for {failed.Count} file(s): {sample}");
        }
    }

    private static async Task CollectExtractedFilesAsync(
        GameManifest targetManifest,
        GameManifest verifyManifest,
        OfficialWorkspace workspace,
        Dictionary<string, string> staged,
        CancellationToken ct)
    {
        var root = LongPath.Full(workspace.Extracted);
        foreach (var sourceIo in Directory.EnumerateFiles(LongPath.Io(root), "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var source = LongPath.Strip(sourceIo);
            var relative = Path.GetRelativePath(root, source).Replace('\\', '/');
            if (!PathSafety.TryNormalise(relative, out relative, out _)) continue;
            if (relative.Equals("patch.json", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("delete_files.txt", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("package_files", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("vfs_files/vfs_patch/", StringComparison.OrdinalIgnoreCase))
                continue;

            const string filesPrefix = "vfs_files/files/";
            var target = relative.StartsWith(filesPrefix, StringComparison.OrdinalIgnoreCase)
                ? relative[filesPrefix.Length..]
                : relative;
            var expected = verifyManifest.Find(target) ?? targetManifest.Find(target);
            if (expected is null) continue;
            if (await MatchesAsync(source, expected, sizeOnly: false, ct).ConfigureAwait(false))
                staged[target] = source;
        }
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

    private static string? NormaliseOfficialMd5(string? md5) =>
        md5 is { Length: 32 } ? md5.ToLowerInvariant() : null;

    private sealed record OfficialWorkspace(
        string Archives, string Metadata, string Extracted,
        string Patched, string Payload);

    private sealed record OfficialDownloads(
        IReadOnlyList<string> Volumes,
        string PatchInfo,
        string VerifyFiles,
        int DownloadedFiles,
        long DownloadedBytes);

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
