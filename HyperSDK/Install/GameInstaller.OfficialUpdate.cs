using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HyperSDK.Content;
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

        RequireCleanManifest(request.TargetManifest);
        var pump = new ProgressPump(this, progress, InstallOperation.Update, _options.ProgressInterval);
        var preDownloadCandidate = CanReusePreDownload(request, package)
            ? request.PreDownloadStagingRoot
            : null;
        var reusablePreDownload = preDownloadCandidate is not null &&
                                  package.Parts.Count > 0 &&
                                  !string.IsNullOrWhiteSpace(package.Password) &&
                                  await HasCompletePreDownloadAsync(package, preDownloadCandidate, pump, ct)
            ? preDownloadCandidate
            : null;
        var regularPackageSize = reusablePreDownload is null &&
                                 package.RegularPackage is { IsSizeAuthoritative: false } regular &&
                                 _downloader is IFileSizeProbe sizeProbe
            ? await sizeProbe.TryGetSizeAsync(regular.Url, ct).ConfigureAwait(false)
            : null;

        var estimated = OfficialPayloadBytes(package, reusablePreDownload, regularPackageSize);
        Preflight(staging, root, estimated);

        var pending = new PendingOperation
        {
            Operation = InstallOperation.Update,
            TargetVersion = request.TargetVersion,
            FromVersion = state?.Version ?? package.SourceVersion,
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
            Branch = request.Branch ?? state?.Branch,
            Pending = pending,
        };

        await store.SaveAsync(baseline, ct).ConfigureAwait(false);
        Fault(InstallFaultPoint.PendingWritten, root);
        var journal = InstallJournal.Create(root);

        try
        {
            var workspace = PrepareOfficialWorkspace(staging);
            var downloaded = await DownloadOfficialPayloadAsync(
                package, reusablePreDownload, regularPackageSize, workspace, pump, ct).ConfigureAwait(false);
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

            var extractedFiles = await ExtractOfficialArchiveAsync(
                downloaded.Volumes, package, downloaded.IsEncrypted,
                workspace.Extracted, pump, ct).ConfigureAwait(false);

            var staged = await PrepareOfficialFilesAsync(
                request, patchManifest, verifyManifest, root, workspace, pump, ct).ConfigureAwait(false);
            var removals = ReadOfficialRemovals(
                workspace.Extracted, request.TargetManifest, staged.Keys);
            Fault(InstallFaultPoint.DecompressComplete, root);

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
            await CommitAsync(
                store, baseline, journal, request.TargetManifest, request.TargetVersion, staging,
                InstallOperation.Update, ct).ConfigureAwait(false);
            if (preDownloadCandidate is { Length: > 0 } preDownload)
                DurableFile.TryDeleteDirectory(preDownload);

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
        finally
        {
            await journal.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>预检所需的工作区字节数：待下载归档、patch.json、verify_files 与解压后大小。更新确认框共用此公式。</summary>
    internal static long OfficialPayloadBytes(
        OfficialPatchPackage package, string? reusablePreDownload, long? regularPackageSize) =>
        checked(EstimateOfficialDownloadBytes(package, reusablePreDownload, regularPackageSize) +
                (package.PatchInfo?.Size ?? 0) +
                (package.VerifyFiles?.Size ?? 0) +
                Math.Max(0, package.ExpandedSize));

    /// <summary>
    /// 为更新确认框估算官方 v2 更新。预下载缓存只按文件名和大小判断是否完整，避免点击按钮时对数 GB 分卷做 MD5；
    /// 真正开始更新时安装器仍会逐卷校验，校验失败会改下普通 ZIP。
    /// </summary>
    public static UpdateEstimate EstimateOfficialUpdate(
        string appCode,
        OfficialPatchPackage package,
        string installRoot,
        string stagingRoot,
        string? preDownloadStaging,
        string? preDownloadSourceVersion,
        string? preDownloadTargetVersion,
        long? probedRegularSize)
    {
        ArgumentNullException.ThrowIfNull(package);

        var identityMatches = preDownloadStaging is { Length: > 0 } &&
                              string.Equals(preDownloadSourceVersion, package.SourceVersion, StringComparison.Ordinal) &&
                              string.Equals(preDownloadTargetVersion, package.TargetVersion, StringComparison.Ordinal);
        var payload = identityMatches ? InstallPaths.PayloadDirectory(preDownloadStaging!) : null;
        var reusable = payload is not null &&
                       package.Parts.Count > 0 &&
                       !string.IsNullOrWhiteSpace(package.Password) &&
                       package.Parts.All(part => DurableFile.LengthOf(Path.Combine(payload, part.FileName)) == part.Size);
        var reusableStaging = reusable ? preDownloadStaging : null;

        long patchBytes;
        if (reusable)
        {
            patchBytes = package.Parts.Sum(static part => Math.Max(0, part.Size));
        }
        else if (package.RegularPackage is { } regular)
        {
            patchBytes = regular.IsSizeAuthoritative ? regular.Size : probedRegularSize ?? regular.Size;
        }
        else
        {
            patchBytes = package.Parts.Sum(static part => Math.Max(0, part.Size));
        }

        var requiredPayload = OfficialPayloadBytes(package, reusableStaging, probedRegularSize);
        var (required, available) = Requirement(stagingRoot, installRoot, requiredPayload);
        return new UpdateEstimate
        {
            AppCode = appCode,
            TargetVersion = package.TargetVersion,
            HasPatchInfo = true,
            PatchBytes = Math.Max(0, patchBytes),
            PreDownloadedBytes = reusable ? Math.Max(0, patchBytes) : 0,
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

    internal static bool CanReusePreDownload(UpdateRequest request, OfficialPatchPackage package) =>
        request.PreDownloadStagingRoot is { Length: > 0 } &&
        string.Equals(request.PreDownloadSourceVersion, package.SourceVersion, StringComparison.Ordinal) &&
        string.Equals(request.PreDownloadTargetVersion, package.TargetVersion, StringComparison.Ordinal);

    private static long EstimateOfficialDownloadBytes(
        OfficialPatchPackage package,
        string? preDownloadStaging,
        long? regularPackageSize)
    {
        if (preDownloadStaging is null)
        {
            if (package.RegularPackage is { } regular && regular.IsSizeAuthoritative)
                return Math.Max(0, regular.Size);

            return Math.Max(0, regularPackageSize ?? 0);
        }

        var payload = preDownloadStaging is { Length: > 0 }
            ? InstallPaths.PayloadDirectory(preDownloadStaging)
            : null;
        long bytes = 0;
        foreach (var part in package.Parts)
        {
            if (payload is not null && DurableFile.LengthOf(Path.Combine(payload, part.FileName)) == part.Size)
                continue;
            bytes = checked(bytes + part.Size);
        }

        return bytes;
    }

    private static async Task<bool> HasCompletePreDownloadAsync(
        OfficialPatchPackage package, string staging, ProgressPump pump, CancellationToken ct)
    {
        if (package.Parts.Count == 0 || string.IsNullOrWhiteSpace(package.Password)) return false;

        var payload = InstallPaths.PayloadDirectory(staging);
        pump.Begin(DownloadPhase.Check, package.Parts.Sum(static part => Math.Max(0, part.Size)));
        foreach (var part in package.Parts)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(payload, part.FileName);
            if (!await MatchesOfficialAsync(path, part.Size, part.Md5, ct).ConfigureAwait(false))
                return false;

            pump.Add(part.Size, part.FileName);
        }

        pump.Complete();
        return true;
    }

    private static OfficialWorkspace PrepareOfficialWorkspace(string staging)
    {
        var root = Path.Combine(staging, "official-v2");
        var extracted = Path.Combine(root, "extracted");
        var patched = Path.Combine(root, "official-patched");
        if (DurableFile.DirectoryExists(extracted) && !DurableFile.TryDeleteDirectory(extracted))
            throw new InstallException("The previous official patch extraction directory could not be cleared.");
        if (DurableFile.DirectoryExists(patched) && !DurableFile.TryDeleteDirectory(patched))
            throw new InstallException("The previous official patch output directory could not be cleared.");

        var workspace = new OfficialWorkspace(
            root,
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
        string? preDownloadStaging,
        long? regularPackageSize,
        OfficialWorkspace workspace,
        ProgressPump pump,
        CancellationToken ct)
    {
        var useEncryptedPreDownload = preDownloadStaging is not null;
        var regular = package.RegularPackage;
        if (!useEncryptedPreDownload && regular is null)
            throw new InstallException("The official update has no usable regular patch archive.");

        var archiveBytes = useEncryptedPreDownload
            ? package.Parts.Sum(static part => Math.Max(0, part.Size))
            : Math.Max(0, regular!.IsSizeAuthoritative ? regular.Size : regularPackageSize ?? 0);
        var total = checked(archiveBytes +
                            (package.PatchInfo?.Size ?? 0) +
                            (package.VerifyFiles?.Size ?? 0));
        pump.Begin(DownloadPhase.Download, total);

        var volumes = new List<string>(useEncryptedPreDownload
            ? package.Parts.Count
            : 1);
        long transferred = 0;
        var files = 0;
        if (useEncryptedPreDownload)
        {
            foreach (var part in package.Parts)
            {
                ct.ThrowIfCancellationRequested();
                var reusable = preDownloadStaging is null
                    ? null
                    : Path.Combine(InstallPaths.PayloadDirectory(preDownloadStaging), part.FileName);

                if (reusable is not null)
                {
                    if (!await MatchesOfficialAsync(reusable, part.Size, part.Md5, ct).ConfigureAwait(false))
                        throw new InstallException($"Pre-download archive volume '{part.FileName}' is incomplete.");

                    volumes.Add(reusable);
                    pump.Add(part.Size, part.FileName);
                    continue;
                }

                var destination = Path.Combine(workspace.Archives, part.FileName);
                if (!await MatchesOfficialAsync(destination, part.Size, part.Md5, ct).ConfigureAwait(false))
                {
                    await _downloader.DownloadAsync(
                        new FileDownloadRequest
                        {
                            Source = part.Url,
                            DestinationPath = destination,
                            ExpectedSize = part.Size,
                            ExpectedMd5 = part.Md5,
                            AllowResume = true,
                            RelativePath = part.FileName,
                        }, pump.ByteSink(part.FileName), ct).ConfigureAwait(false);
                    transferred += part.Size;
                    files++;
                }
                else
                {
                    pump.Add(part.Size, part.FileName);
                }

                if (!await MatchesOfficialAsync(destination, part.Size, part.Md5, ct).ConfigureAwait(false))
                    throw new InstallException($"Official archive volume '{part.FileName}' failed verification.");
                volumes.Add(destination);
            }
        }
        else
        {
            var destination = Path.Combine(workspace.Archives, SafeArchiveFileName(regular!.Url));
            var expectedSize = regular.IsSizeAuthoritative ? regular.Size : regularPackageSize ?? -1;
            if (!await MatchesOfficialAsync(
                    destination,
                    expectedSize,
                    regular.Md5,
                    ct).ConfigureAwait(false))
            {
                var downloaded = await _downloader.DownloadAsync(
                    new FileDownloadRequest
                    {
                        Source = regular.Url,
                        DestinationPath = destination,
                        ExpectedSize = expectedSize,
                        ExpectedMd5 = regular.Md5,
                        AllowResume = true,
                        RelativePath = Path.GetFileName(destination),
                    }, pump.ByteSink(Path.GetFileName(destination)), ct).ConfigureAwait(false);
                transferred += Math.Max(0, downloaded.Size);
                files++;
            }
            else
            {
                pump.Add(Math.Max(0, expectedSize), Path.GetFileName(destination));
            }

            if (!await MatchesOfficialAsync(
                    destination,
                    expectedSize,
                    regular.Md5,
                    ct).ConfigureAwait(false))
                throw new InstallException("The official regular patch archive failed verification.");
            if (expectedSize < 0)
            {
                var actualSize = DurableFile.LengthOf(destination);
                if (actualSize < 0) throw new InstallException("The official regular patch archive disappeared.");
                pump.SetTotal(checked(actualSize +
                                      (package.PatchInfo?.Size ?? 0) +
                                      (package.VerifyFiles?.Size ?? 0)));
            }
            volumes.Add(destination);
        }

        var patchInfoDownload = await DownloadOfficialMetadataAsync(
            package.PatchInfo, Path.Combine(workspace.Metadata, "patch.json"), pump, ct).ConfigureAwait(false);
        var verifyFilesDownload = await DownloadOfficialMetadataAsync(
            package.VerifyFiles, Path.Combine(workspace.Metadata, "verify_files"), pump, ct).ConfigureAwait(false);
        transferred += patchInfoDownload.BytesTransferred + verifyFilesDownload.BytesTransferred;
        files += patchInfoDownload.WasDownloaded ? 1 : 0;
        files += verifyFilesDownload.WasDownloaded ? 1 : 0;
        pump.Complete();

        return new OfficialDownloads(
            volumes, patchInfoDownload.Path, verifyFilesDownload.Path,
            files, transferred, useEncryptedPreDownload);
    }

    private async Task<MetadataDownload> DownloadOfficialMetadataAsync(
        OfficialRemoteFile? file, string destination, ProgressPump pump, CancellationToken ct)
    {
        if (file is null) throw new InstallException("The official patch metadata is incomplete.");
        var wasDownloaded = false;
        long bytesTransferred = 0;
        if (!await MatchesOfficialAsync(destination, file.Size, file.Md5, ct).ConfigureAwait(false))
        {
            var downloaded = await _downloader.DownloadAsync(
                new FileDownloadRequest
                {
                    Source = file.Url,
                    DestinationPath = destination,
                    ExpectedSize = file.Size,
                    ExpectedMd5 = file.Md5,
                    AllowResume = true,
                    RelativePath = Path.GetFileName(destination),
                }, pump.ByteSink(Path.GetFileName(destination)), ct).ConfigureAwait(false);
            wasDownloaded = true;
            bytesTransferred = Math.Max(0, downloaded.Size);
        }
        else
        {
            pump.Add(file.Size, Path.GetFileName(destination));
        }

        if (!await MatchesOfficialAsync(destination, file.Size, file.Md5, ct).ConfigureAwait(false))
            throw new InstallException($"Official metadata '{Path.GetFileName(destination)}' failed verification.");
        return new MetadataDownload(destination, wasDownloaded, bytesTransferred);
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
        OfficialPatchPackage package,
        bool encrypted,
        string extracted,
        ProgressPump pump,
        CancellationToken ct)
    {
        pump.Begin(DownloadPhase.Decompress, Math.Max(1, package.ExpandedSize));
        long last = 0;
        var adapter = new InlineProgress<ArchiveEntryProgress>(value =>
        {
            var delta = value.BytesWritten - Interlocked.Exchange(ref last, value.BytesWritten);
            if (delta > 0) pump.Add(delta, value.EntryName);
        });
        ExtractionReport report;
        if (encrypted)
        {
            if (string.IsNullOrWhiteSpace(package.Password))
                throw new InstallException("The pre-download archive password was not published.");

            report = await ArchiveExtractor.ExtractWithPasswordAsync(
                volumes, package.Password, extracted, ZipSlipPolicy.Fail, adapter, ct).ConfigureAwait(false);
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
        ProgressPump pump,
        CancellationToken ct)
    {
        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await CollectExtractedFilesAsync(
            request.TargetManifest, verifyManifest, workspace, staged, ct).ConfigureAwait(false);

        pump.Begin(
            DownloadPhase.Decompress,
            patchManifest.Files.Sum(static file => Math.Max(0, file.Size)));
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

            if (file.LocalPath is { Length: > 0 })
            {
                var local = ResolveOfficialPath(workspace.Extracted, file.LocalPath);
                if (await MatchesAsync(local, expected, sizeOnly: false, ct).ConfigureAwait(false))
                    staged[target] = local;
            }

            if (!staged.ContainsKey(target))
            {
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
                        break;
                    }

                    DurableFile.TryDelete(output);
                }
            }

            patchProgress.Complete();
        }
        pump.Complete();

        pump.Begin(DownloadPhase.Check, verifyManifest.TotalSize);
        var fallback = new List<ManifestFile>();
        foreach (var expected in verifyManifest.Files)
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

            fallback.Add(expected);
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
        string Root, string Archives, string Metadata, string Extracted,
        string Patched, string Payload);

    private sealed record OfficialDownloads(
        IReadOnlyList<string> Volumes,
        string PatchInfo,
        string VerifyFiles,
        int DownloadedFiles,
        long DownloadedBytes,
        bool IsEncrypted);

    private sealed record MetadataDownload(string Path, bool WasDownloaded, long BytesTransferred);

    private static string SafeArchiveFileName(Uri url)
    {
        var fileName = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InstallException("The official regular patch URL has no safe file name.");
        return fileName;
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
