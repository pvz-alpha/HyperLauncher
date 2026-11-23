using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.Json;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperSDK.Install;

public sealed partial class GameInstaller
{
    private readonly IFileDownloader _downloader;
    private readonly IPatchApplier _patchApplier;
    private readonly InstallerOptions _options;

    public GameInstaller(
        IFileDownloader downloader,
        IPatchApplier? patchApplier = null,
        InstallerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        _downloader = downloader;
        _patchApplier = patchApplier ?? NotSupportedPatchApplier.Instance;
        _options = options ?? new InstallerOptions();
    }

    public event EventHandler<InstallProgress>? ProgressChanged;

    public IPatchApplier PatchApplier => _patchApplier;

    public InstallerOptions Options => _options;

    internal Action<InstallFaultPoint, string?>? FaultHook { get; set; }

    public static async Task<InstallInspection> InspectAsync(string installRoot, CancellationToken ct = default)
    {
        var root = LongPath.Full(installRoot);
        var store = new InstallStateStore(root);
        if (!DurableFile.Exists(store.StateFile) && !DurableFile.Exists(InstallPaths.LockFile(root)) &&
            !DurableFile.Exists(InstallPaths.JournalFile(root)))
            return await InspectConfigAsync(root, ct).ConfigureAwait(false);

        using var probe = store.TryAcquireLock();
        if (probe is null)
        {
            return new InstallInspection
            {
                InstallRoot = root,
                Condition = InstallCondition.Busy,
                Recommended = RecoveryAction.None,
                State = await store.LoadAsync(ct).ConfigureAwait(false),
            };
        }

        return await InspectUnlockedAsync(store, ct).ConfigureAwait(false);
    }

    private static async Task<InstallInspection> InspectUnlockedAsync(InstallStateStore store, CancellationToken ct)
    {
        var root = store.InstallRoot;
        var state = await store.LoadForOperationAsync(ct).ConfigureAwait(false);

        if (state is null)
            return await InspectConfigAsync(root, ct).ConfigureAwait(false);

        if (state.Pending is not { } pending)
        {
            // 完成状态是事务提交点；崩溃若发生在其后的清理阶段，只需丢弃残留回滚数据。
            DurableFile.TryDelete(InstallPaths.JournalFile(root));
            DurableFile.TryDeleteDirectory(InstallPaths.RollbackDirectory(root));
            var config = await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false);
            if (config?.Version is { } current) state = state with { Version = current, AppCode = config.AppCode };

            return new InstallInspection
            {
                InstallRoot = root,
                Condition = state.IsInstalled ? InstallCondition.Installed : InstallCondition.NotInstalled,
                Recommended = RecoveryAction.None,
                State = state,
            };
        }

        var (condition, recommended) = pending.Operation switch
        {
            InstallOperation.Install => (
                InstallCondition.InterruptedInstall,
                HasStagedWork(pending) ? RecoveryAction.Resume : RecoveryAction.Discard),
            InstallOperation.Update => (InstallCondition.InterruptedUpdate, RecoveryForTransfer(root, pending)),
            InstallOperation.Repair => (InstallCondition.InterruptedRepair, RecoveryForTransfer(root, pending)),
            InstallOperation.Uninstall => (InstallCondition.InterruptedUninstall, RecoveryAction.Resume),
            _ => (InstallCondition.Installed, RecoveryAction.None),
        };

        return new InstallInspection
        {
            InstallRoot = root,
            Condition = condition,
            Recommended = recommended,
            State = state,
        };
    }

    private static async Task<InstallInspection> InspectConfigAsync(string root, CancellationToken ct)
    {
        var config = await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false);
        return new InstallInspection
        {
            InstallRoot = root,
            Condition = config?.Version is { Length: > 0 } ? InstallCondition.Installed : InstallCondition.NotInstalled,
            Recommended = RecoveryAction.None,
            State = config is null ? null : new InstallStateDocument
            {
                AppCode = config.AppCode,
                InstallRoot = root,
                Version = config.Version,
            },
        };
    }

    private static RecoveryAction RecoveryForTransfer(string root, PendingOperation pending) =>
        DurableFile.LengthOf(InstallPaths.JournalFile(root)) <= 0 && HasStagedWork(pending)
            ? RecoveryAction.Resume : RecoveryAction.RollBack;

    private static bool HasStagedWork(PendingOperation pending) =>
        pending.StagingDirectory is { Length: > 0 } dir && HasAnyFile(dir);

    private static bool HasAnyFile(string directory)
    {
        var io = LongPath.Io(directory);
        if (!Directory.Exists(io)) return false;

        try
        {
            return Directory.EnumerateFiles(io, "*", SearchOption.AllDirectories).Any();
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static async Task<InstallRecoveryReport> RecoverAsync(
        string installRoot, RecoveryDecision decision = RecoveryDecision.Automatic, CancellationToken ct = default)
    {
        var root = LongPath.Full(installRoot);
        var store = new InstallStateStore(root);
        using var heldLock = store.TryAcquireLock() ?? throw new InstallLockedException(root);
        var inspection = await InspectUnlockedAsync(store, ct).ConfigureAwait(false);

        if (!inspection.RequiresRecovery)
        {
            return new InstallRecoveryReport
            {
                Was = inspection.Condition,
                Applied = RecoveryAction.None,
                Version = inspection.Version,
                IsConsistent = true,
            };
        }

        var state = inspection.State!;
        var pending = state.Pending!;
        var action = decision switch
        {
            RecoveryDecision.Automatic => inspection.Recommended,
            RecoveryDecision.Resume => RecoveryAction.Resume,
            RecoveryDecision.RollBack => RecoveryAction.RollBack,
            RecoveryDecision.Discard => RecoveryAction.Discard,
            _ => inspection.Recommended,
        };

        var restored = 0;
        var deleted = 0;
        var stagingPreserved = false;
        var recoveryComplete = true;
        string? version = state.Version;

        switch (action)
        {
            case RecoveryAction.Resume:
                if (pending.Journalled)
                {
                    var records = await InstallJournal.ReadAsync(root, ct).ConfigureAwait(false);
                    var unwind = await InstallJournal.TryUnwindAsync(root, records, ct).ConfigureAwait(false);
                    restored = unwind.Undone;
                    recoveryComplete = unwind.IsComplete;
                }
                stagingPreserved = HasStagedWork(pending);
                break;

            case RecoveryAction.RollBack:
            {
                var records = await InstallJournal.ReadAsync(root, ct).ConfigureAwait(false);
                var unwind = await InstallJournal.TryUnwindAsync(root, records, ct).ConfigureAwait(false);
                restored = unwind.Undone;
                recoveryComplete = unwind.IsComplete;
                version = pending.FromVersion ?? state.Version;
                if (recoveryComplete) DiscardStaging(pending);
                break;
            }

            case RecoveryAction.Discard:
            {
                if (pending.Journalled)
                {
                    var records = await InstallJournal.ReadAsync(root, ct).ConfigureAwait(false);
                    var unwind = await InstallJournal.TryUnwindAsync(root, records, ct).ConfigureAwait(false);
                    restored = unwind.Undone;
                    recoveryComplete = unwind.IsComplete;
                }
                else if (pending.OwnsRoot)
                {
                    deleted = DeleteEverythingExceptBookkeeping(root);
                    recoveryComplete = IsEffectivelyEmpty(root);
                }

                version = pending.FromVersion;
                if (recoveryComplete) DiscardStaging(pending);
                break;
            }
        }

        if (recoveryComplete)
        {
            DurableFile.TryDelete(InstallPaths.JournalFile(root));
            DurableFile.TryDeleteDirectory(InstallPaths.RollbackDirectory(root));
        }

        var next = state with
        {
            Version = version,
            Pending = recoveryComplete ? null : pending,
            LastResult = new OperationOutcome
            {
                Operation = pending.Operation,
                Status = recoveryComplete && action != RecoveryAction.Resume
                    ? InstallStatus.RolledBack
                    : InstallStatus.Cancelled,
                At = DateTimeOffset.UtcNow,
                Version = version,
                Error = recoveryComplete
                    ? $"recovered from an interrupted {pending.Operation} ({action})"
                    : $"recovery of an interrupted {pending.Operation} could not restore every file",
            },
        };

        await store.SaveAsync(next, ct).ConfigureAwait(false);

        return new InstallRecoveryReport
        {
            Was = inspection.Condition,
            Applied = action,
            FilesRestored = restored,
            FilesDeleted = deleted,
            StagingPreserved = stagingPreserved,
            Version = version,
            IsConsistent = recoveryComplete,
        };
    }

    private static void DiscardStaging(PendingOperation pending)
    {
        if (pending.StagingDirectory is { Length: > 0 } dir) DurableFile.TryDeleteDirectory(dir);
    }

    private static int DeleteEverythingExceptBookkeeping(string root)
    {
        var deleted = 0;
        var io = LongPath.Io(root);
        if (!Directory.Exists(io)) return 0;

        foreach (var entry in Directory.EnumerateFileSystemEntries(io))
        {
            if (InstallPaths.IsBookkeeping(Path.GetFileName(entry)))
                continue;

            if (Directory.Exists(entry))
            {
                deleted += CountFiles(entry);
                DurableFile.TryDeleteDirectory(entry);
            }
            else if (DurableFile.TryDelete(entry))
            {
                deleted++;
            }
        }

        return deleted;
    }

    private static int CountFiles(string directory)
    {
        try { return Directory.EnumerateFiles(LongPath.Io(directory), "*", SearchOption.AllDirectories).Count(); }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    public async Task<InstallResult> InstallAsync(
        InstallRequest request, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireCleanManifest(request.Manifest);

        var root = LongPath.Full(request.InstallRoot);
        var staging = LongPath.Full(request.StagingRoot ?? InstallPaths.DefaultStagingRoot(root));
        var store = new InstallStateStore(root);
        var started = Stopwatch.GetTimestamp();

        using var heldLock = store.TryAcquireLock() ?? throw new InstallLockedException(root);
        var state = await store.LoadForOperationAsync(ct).ConfigureAwait(false);
        RequireResumableOrClean(root, state, InstallOperation.Install, request.Version);

        var rootExisted = DurableFile.DirectoryExists(root);
        var ownsRoot = !rootExisted || IsEffectivelyEmpty(root);
        if (!ownsRoot && !request.AllowNonEmptyTarget)
        {
            throw new InstallException(
                $"'{root}' already contains files. Set {nameof(InstallRequest.AllowNonEmptyTarget)} to install over them.");
        }

        var packages = request.Packages ?? [];
        var useFullPackageArchive = packages.Count > 0 &&
                                    packages.Any(static package => package.Url is not null);
        var officialDownload = useFullPackageArchive && request.OfficialCacheId is { } cacheId
            ? OfficialStaging.FindDirectory(root, cacheId, "download")
            : null;
        var estimatedBytes = checked(request.Manifest.TotalSize + packages.Sum(p => p.Size));
        var payloadBytes = request.TotalBytes > 0
            ? Math.Max(estimatedBytes, request.TotalBytes)
            : estimatedBytes;
        Preflight(staging, root, payloadBytes);

        var pump = new ProgressPump(this, progress, InstallOperation.Install, _options.ProgressInterval);

        var pending = new PendingOperation
        {
            Operation = InstallOperation.Install,
            TargetVersion = request.Version,
            FromVersion = state?.Version,
            Phase = DownloadPhase.Download,
            StartedAt = DateTimeOffset.UtcNow,
            ProcessId = Environment.ProcessId,
            StagingDirectory = staging,
            OwnsRoot = ownsRoot,
            Journalled = !ownsRoot,
        };

        var baseline = (state ?? new InstallStateDocument()) with
        {
            AppCode = request.AppCode ?? state?.AppCode,
            InstallRoot = root,
            Branch = request.Branch ?? state?.Branch,
            Pending = pending,
        };

        await store.SaveAsync(baseline, ct).ConfigureAwait(false);
        Fault(InstallFaultPoint.PendingWritten, root);

        var journal = ownsRoot ? InstallJournal.InMemory(root) : InstallJournal.Create(root);

        try
        {
            if (useFullPackageArchive)
            {
                var payload = InstallPaths.PayloadDirectory(staging);
                if (DurableFile.DirectoryExists(payload) && !DurableFile.TryDeleteDirectory(payload))
                    throw new InstallException("The previous full-install extraction directory could not be cleared.");
            }

            var tasks = (await PlanInstallAsync(request.Manifest, root, staging, ct).ConfigureAwait(false)).ToList();

            var downloaded = useFullPackageArchive
                ? await RunArchiveDownloadPhaseAsync(
                    packages, request.FileUrlPrefix, staging, officialDownload, pump, ct).ConfigureAwait(false)
                : await RunDownloadPhaseAsync(
                    tasks, packages, request.FileUrlPrefix, staging, pump, ct).ConfigureAwait(false);
            Fault(InstallFaultPoint.DownloadComplete, root);

            int extracted;
            if (useFullPackageArchive)
            {
                await RunPackageCheckPhaseAsync(downloaded.Packages, pump, ct).ConfigureAwait(false);
                Fault(InstallFaultPoint.CheckComplete, root);

                extracted = await RunArchiveDecompressPhaseAsync(
                    downloaded.Packages, tasks, staging, request.Manifest.TotalSize, pump, ct)
                    .ConfigureAwait(false);

                AddFullPackageMetadataTasks(tasks, root, staging);

                // 官方整包安装以 game_files 为最终清单；只有归档未覆盖或内容损坏
                // 的项目才回退到 files/ 下的单文件下载。
                var fallback = tasks
                    .Where(static task => task.NeedsCopy && !task.Verified && task.Action == FileAction.Download)
                    .ToArray();
                if (fallback.Length > 0)
                {
                    var extra = await RunDownloadPhaseAsync(
                        fallback, [], request.FileUrlPrefix, staging, pump, ct).ConfigureAwait(false);
                    await RunCheckPhaseAsync(fallback, [], request.FileUrlPrefix, pump, ct)
                        .ConfigureAwait(false);
                    downloaded = new DownloadTally(
                        downloaded.Files + extra.Files,
                        downloaded.Bytes + extra.Bytes,
                        downloaded.Packages);
                }
            }
            else
            {
                await RunCheckPhaseAsync(tasks, downloaded.Packages, request.FileUrlPrefix, pump, ct)
                    .ConfigureAwait(false);
                Fault(InstallFaultPoint.CheckComplete, root);

                extracted = await RunDecompressPhaseAsync(downloaded.Packages, tasks, staging, pump, ct)
                    .ConfigureAwait(false);
            }
            Fault(InstallFaultPoint.DecompressComplete, root);

            var placed = await RunCopyPhaseAsync(tasks, [], journal, pump, FaultHook, ct).ConfigureAwait(false);

            Fault(InstallFaultPoint.BeforeCommit, root);
            await CommitAsync(store, baseline, journal, request.Manifest, request.Version, staging,
                InstallOperation.Install, ct).ConfigureAwait(false);

            return new InstallResult
            {
                Operation = InstallOperation.Install,
                Status = InstallStatus.Completed,
                Version = request.Version,
                FilesDownloaded = downloaded.Files,
                FilesPlaced = placed,
                FilesSkipped = tasks.Count(t => t.Action == FileAction.Skip && !t.NeedsCopy),
                FilesExtracted = extracted,
                BytesTransferred = downloaded.Bytes,
                Duration = Stopwatch.GetElapsedTime(started),
            };
        }
        catch (Exception ex)
        {
            await AbortAsync(store, baseline, journal, root, InstallOperation.Install, ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await journal.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<UpdatePlan> PlanUpdateAsync(
        UpdateRequest request,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireCleanManifest(request.TargetManifest);

        var pump = new ProgressPump(this, progress, InstallOperation.Update, _options.ProgressInterval);
        pump.Begin(DownloadPhase.GameCompleteCheck, request.TargetManifest.Count);

        var root = LongPath.Full(request.InstallRoot);
        var baseManifest = request.BaseManifest ?? await LoadInstalledManifestAsync(root, ct).ConfigureAwait(false);
        var patches = (request.Patches ?? [])
            .ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);

        var lines = new List<PlannedFile>(request.TargetManifest.Count);

        foreach (var file in request.TargetManifest.Files)
        {
            ct.ThrowIfCancellationRequested();

            if (!PathSafety.TryResolve(root, file.Path, out var installed, out _, out _))
            {
                pump.Add(1, file.Path);
                continue;
            }

            if (await MatchesAsync(installed, file, sizeOnly: false, ct).ConfigureAwait(false))
            {
                lines.Add(new PlannedFile { File = file, Action = FileAction.Skip, Reason = "already correct" });
                pump.Add(1, file.Path);
                continue;
            }

            if (patches.TryGetValue(file.Path, out var patch) &&
                await CanUsePatchAsync(installed, file, patch, ct).ConfigureAwait(false))
            {
                lines.Add(new PlannedFile
                {
                    File = file,
                    Action = FileAction.Patch,
                    Patch = patch,
                    Reason = $"delta available ({DiskSpacePlan.Format(patch.PatchSize)} vs {DiskSpacePlan.Format(file.Size)})",
                });
                pump.Add(1, file.Path);
                continue;
            }

            var reason = patches.ContainsKey(file.Path)
                ? "delta unusable, falling back to the full file"
                : DurableFile.Exists(installed) ? "changed" : "new";

            lines.Add(new PlannedFile { File = file, Action = FileAction.Download, Reason = reason });
            pump.Add(1, file.Path);
        }

        if (request.RemoveObsoleteFiles && baseManifest is not null)
        {
            var target = request.TargetManifest;
            foreach (var stale in baseManifest.Files)
            {
                if (target.Contains(stale.Path)) continue;
                if (!PathSafety.TryResolve(root, stale.Path, out var installed, out _, out _)) continue;
                if (!DurableFile.Exists(installed)) continue;

                lines.Add(new PlannedFile
                {
                    File = stale,
                    Action = FileAction.Remove,
                    Reason = "not in the target version",
                });
            }
        }

        pump.Complete();
        return new UpdatePlan { Files = lines };
    }

    /// <summary>
    /// 根据两个远程清单的元数据生成差异计划，不读取或哈希安装目录中的文件。
    /// 渠道切换使用该路径，因为本地文件默认被视为当前渠道的内容。
    /// </summary>
    public UpdatePlan PlanManifestDelta(
        GameManifest baseManifest,
        GameManifest targetManifest,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseManifest);
        ArgumentNullException.ThrowIfNull(targetManifest);
        RequireCleanManifest(baseManifest);
        RequireCleanManifest(targetManifest);

        var pump = new ProgressPump(this, progress, InstallOperation.Update, _options.ProgressInterval);
        pump.Begin(DownloadPhase.GameCompleteCheck, targetManifest.Count + baseManifest.Count);

        var lines = new List<PlannedFile>(targetManifest.Count + baseManifest.Count);
        foreach (var file in targetManifest.Files)
        {
            ct.ThrowIfCancellationRequested();

            var current = baseManifest.Find(file.Path);
            var same = current is { HasHash: true } && file.HasHash &&
                       current.Size == file.Size &&
                       string.Equals(current.Md5, file.Md5, StringComparison.OrdinalIgnoreCase);

            lines.Add(new PlannedFile
            {
                File = file,
                Action = same ? FileAction.Skip : FileAction.Download,
                Reason = same ? "same as current channel manifest" :
                    current is null ? "new in target channel" : "changed in target channel",
            });
            pump.Add(1, file.Path);
        }

        foreach (var stale in baseManifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!targetManifest.Contains(stale.Path))
            {
                lines.Add(new PlannedFile
                {
                    File = stale,
                    Action = FileAction.Remove,
                    Reason = "not in target channel manifest",
                });
            }

            pump.Add(1, stale.Path);
        }

        pump.Complete();
        return new UpdatePlan { Files = lines };
    }

    public async Task<InstallResult> UpdateAsync(
        UpdateRequest request, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var root = LongPath.Full(request.InstallRoot);
        var staging = LongPath.Full(request.StagingRoot ?? InstallPaths.DefaultStagingRoot(root));
        var store = new InstallStateStore(root);
        var started = Stopwatch.GetTimestamp();

        using var heldLock = store.TryAcquireLock() ?? throw new InstallLockedException(root);
        var state = await store.LoadForOperationAsync(ct).ConfigureAwait(false);
        RequireResumableOrClean(root, state, InstallOperation.Update, request.TargetVersion);

        if (request.ExpectedSourceConfig is { } expected &&
            await Games.GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false) != expected)
            throw new InstallException("The installed channel or version changed after the switch was planned.");

        if (request.OfficialPatch is not null)
        {
            return await UpdateOfficialAsync(
                request, root, staging, store, state, started, progress, ct).ConfigureAwait(false);
        }

        var plan = request.PrecomputedPlan ?? await PlanUpdateAsync(request, ct: ct).ConfigureAwait(false);
        var packages = request.Packages ?? [];
        Preflight(staging, root, plan.StagingBytes + packages.Sum(p => p.Size));

        var pump = new ProgressPump(this, progress, InstallOperation.Update, _options.ProgressInterval);

        var pending = new PendingOperation
        {
            Operation = InstallOperation.Update,
            TargetVersion = request.TargetVersion,
            FromVersion = state?.Version,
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
            var tasks = BuildTasksFromPlan(plan, root, staging);
            var removals = plan.Files.Where(f => f.Action == FileAction.Remove).Select(f => f.File.Path).ToArray();

            var downloaded = await RunDownloadPhaseAsync(
                tasks, packages, request.FileUrlPrefix, staging, pump, ct,
                request.PatchUrlPrefix).ConfigureAwait(false);
            Fault(InstallFaultPoint.DownloadComplete, root);

            await RunCheckPhaseAsync(tasks, downloaded.Packages, request.FileUrlPrefix, pump, ct)
                .ConfigureAwait(false);
            Fault(InstallFaultPoint.CheckComplete, root);

            var extracted = await RunDecompressPhaseAsync(downloaded.Packages, tasks, staging, pump, ct)
                .ConfigureAwait(false);
            var patched = await ApplyPatchesAsync(tasks, request.FileUrlPrefix, staging, pump, ct).ConfigureAwait(false);
            Fault(InstallFaultPoint.DecompressComplete, root);

            var placed = await RunCopyPhaseAsync(tasks, removals, journal, pump, FaultHook, ct).ConfigureAwait(false);

            Fault(InstallFaultPoint.BeforeCommit, root);
            await CommitAsync(store, baseline, journal, request.TargetManifest, request.TargetVersion, staging,
                InstallOperation.Update, ct).ConfigureAwait(false);

            return new InstallResult
            {
                Operation = InstallOperation.Update,
                Status = InstallStatus.Completed,
                Version = request.TargetVersion,
                FilesDownloaded = downloaded.Files,
                FilesPatched = patched,
                FilesPlaced = placed,
                FilesRemoved = removals.Length,
                FilesSkipped = plan.SkipCount,
                FilesExtracted = extracted,
                BytesTransferred = downloaded.Bytes,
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

    public async Task<VerificationReport> VerifyAsync(
        VerifyRequest request, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var root = LongPath.Full(request.InstallRoot);
        var started = Stopwatch.GetTimestamp();
        var pump = new ProgressPump(this, progress, InstallOperation.Verify, _options.ProgressInterval);
        pump.Begin(DownloadPhase.GameCompleteCheck, request.Manifest.Count);

        var missing = new ConcurrentBag<ManifestFile>();
        var mismatched = new ConcurrentBag<FileMismatch>();
        long bytes = 0;

        await Parallel.ForEachAsync(
            request.Manifest.Files,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.HashConcurrency), CancellationToken = ct },
            async (file, token) =>
            {
                if (!PathSafety.TryResolve(root, file.Path, out var full, out _, out _))
                {
                    missing.Add(file);
                    pump.Add(1, file.Path);
                    return;
                }

                var size = DurableFile.LengthOf(full);
                if (size < 0)
                {
                    missing.Add(file);
                    pump.Add(1, file.Path);
                    return;
                }

                if (size != file.Size)
                {
                    mismatched.Add(new FileMismatch(file, MismatchKind.Size, size, null));
                    pump.Add(1, file.Path);
                    return;
                }

                if (!request.SizeOnly && file.HasHash)
                {
                    var actual = await DurableFile.TryComputeMd5Async(full, pump.ByteSink(file.Path), token)
                        .ConfigureAwait(false);
                    if (actual is null)
                        mismatched.Add(new FileMismatch(file, MismatchKind.Unreadable, size, null));
                    else if (!string.Equals(actual, file.Md5, StringComparison.Ordinal))
                        mismatched.Add(new FileMismatch(file, MismatchKind.Hash, size, actual));
                }

                Interlocked.Add(ref bytes, size);
                pump.Add(1, file.Path);
            }).ConfigureAwait(false);

        pump.Complete();

        var unexpected = request.ReportUnexpectedFiles
            ? FindUnexpectedFiles(root, request.Manifest)
            : [];

        return new VerificationReport
        {
            Missing = [.. missing.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)],
            Mismatched = [.. mismatched.OrderBy(m => m.Entry.Path, StringComparer.OrdinalIgnoreCase)],
            Unexpected = unexpected,
            FilesChecked = request.Manifest.Count,
            BytesChecked = Interlocked.Read(ref bytes),
            Duration = Stopwatch.GetElapsedTime(started),
        };
    }

    private static List<string> FindUnexpectedFiles(string root, GameManifest manifest)
    {
        var io = LongPath.Io(root);
        if (!Directory.Exists(io)) return [];

        var found = new List<string>();
        foreach (var path in Directory.EnumerateFiles(io, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(io, path).Replace('\\', '/');
            if (InstallPaths.IsBookkeeping(relative)) continue;
            if (manifest.Contains(relative)) continue;
            found.Add(relative);
        }

        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    public async Task<InstallResult> RepairAsync(
        RepairRequest request, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireCleanManifest(request.Manifest);

        var root = LongPath.Full(request.InstallRoot);
        var staging = LongPath.Full(request.StagingRoot ?? InstallPaths.DefaultStagingRoot(root));
        var store = new InstallStateStore(root);
        var started = Stopwatch.GetTimestamp();

        using var heldLock = store.TryAcquireLock() ?? throw new InstallLockedException(root);
        var state = await store.LoadForOperationAsync(ct).ConfigureAwait(false);
        RequireResumableOrClean(root, state, InstallOperation.Repair, state?.Version);
        var version = request.InstalledVersion ?? state?.Version;
        var config = await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false);
        if (request.InstalledVersion is not null && config?.Version is not null && config.Version != version)
            throw new InstallException("The installed game version changed after verification.");

        var pump = new ProgressPump(this, progress, InstallOperation.Repair, _options.ProgressInterval);

        var verification = request.Verification ?? await VerifyAsync(
            new VerifyRequest
            {
                InstallRoot = root,
                Manifest = request.Manifest,
                SizeOnly = request.SizeOnly,
            },
            progress, ct).ConfigureAwait(false);

        var damaged = verification.Damaged;
        if (damaged.Count == 0)
        {
            return new InstallResult
            {
                Operation = InstallOperation.Repair,
                Status = InstallStatus.Completed,
                Version = version,
                Verification = verification,
                Duration = Stopwatch.GetElapsedTime(started),
            };
        }

        Preflight(staging, root, damaged.Sum(f => f.Size));

        var pending = new PendingOperation
        {
            Operation = InstallOperation.Repair,
            TargetVersion = version,
            FromVersion = state?.Version,
            Phase = DownloadPhase.Download,
            StartedAt = DateTimeOffset.UtcNow,
            ProcessId = Environment.ProcessId,
            StagingDirectory = staging,
            OwnsRoot = false,
            Journalled = true,
        };

        var baseline = (state ?? new InstallStateDocument()) with { InstallRoot = root, Pending = pending };
        await store.SaveAsync(baseline, ct).ConfigureAwait(false);
        Fault(InstallFaultPoint.PendingWritten, root);

        var journal = InstallJournal.Create(root);

        try
        {
            var tasks = damaged
                .Select(f => new FileTask(f, StagedPathFor(staging, f.Path), FinalPathFor(root, f.Path))
                {
                    Action = FileAction.Download,
                    NeedsCopy = true,
                })
                .ToArray();

            var downloaded = await RunDownloadPhaseAsync(
                tasks, [], request.FileUrlPrefix, staging, pump, ct).ConfigureAwait(false);
            await RunCheckPhaseAsync(tasks, [], request.FileUrlPrefix, pump, ct).ConfigureAwait(false);
            if (config is not null &&
                config != await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false))
                throw new InstallException("The game installation changed while downloading repair files.");

            var placed = await RunCopyPhaseAsync(tasks, [], journal, pump, FaultHook, ct).ConfigureAwait(false);

            Fault(InstallFaultPoint.BeforeCommit, root);
            await CommitAsync(store, baseline, journal, request.Manifest, version, staging,
                InstallOperation.Repair, ct).ConfigureAwait(false);

            return new InstallResult
            {
                Operation = InstallOperation.Repair,
                Status = InstallStatus.Completed,
                Version = version,
                FilesDownloaded = downloaded.Files,
                FilesPlaced = placed,
                BytesTransferred = downloaded.Bytes,
                Verification = verification,
                Duration = Stopwatch.GetElapsedTime(started),
            };
        }
        catch (Exception ex)
        {
            await AbortAsync(store, baseline, journal, root, InstallOperation.Repair, ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await journal.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<UninstallResult> UninstallAsync(
        UninstallRequest request, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var root = LongPath.Full(request.InstallRoot);
        var store = new InstallStateStore(root);

        using var heldLock = store.TryAcquireLock() ?? throw new InstallLockedException(root);
        var state = await store.LoadForOperationAsync(ct).ConfigureAwait(false);
        RequireResumableOrClean(root, state, InstallOperation.Uninstall, null);

        var manifest = request.Manifest ?? await LoadInstalledManifestAsync(root, ct).ConfigureAwait(false);
        IReadOnlyList<string> preserve = request.RemoveUserData
            ? []
            : request.PreservePathPrefixes ?? InstallDefaults.UserDataPrefixes;

        var victims = EnumerateVictims();

        var pump = new ProgressPump(this, progress, InstallOperation.Uninstall, _options.ProgressInterval);
        pump.Begin(DownloadPhase.Copy, victims.Length);

        var pending = new PendingOperation
        {
            Operation = InstallOperation.Uninstall,
            FromVersion = state?.Version,
            Phase = DownloadPhase.Copy,
            StartedAt = DateTimeOffset.UtcNow,
            ProcessId = Environment.ProcessId,
            OwnsRoot = false,
            Journalled = false,
        };

        var baseline = (state ?? new InstallStateDocument()) with { InstallRoot = root, Pending = pending };
        await store.SaveAsync(baseline, ct).ConfigureAwait(false);

        var removed = 0;
        var kept = 0;
        long freed = 0;

        try
        {
            foreach (var relative in victims)
            {
                ct.ThrowIfCancellationRequested();

                if (InstallPaths.IsBookkeeping(relative)) { pump.Add(1, relative); continue; }

                if (IsPreserved(relative, preserve)) { kept++; pump.Add(1, relative); continue; }

                if (!PathSafety.TryResolve(root, relative, out var full, out _, out _)) { pump.Add(1, relative); continue; }

                var size = DurableFile.LengthOf(full);
                if (DurableFile.TryDelete(full))
                {
                    removed++;
                    if (size > 0) freed += size;
                    DurableFile.PruneEmptyDirectories(Path.GetDirectoryName(full)!, root);
                }

                pump.Add(1, relative);
            }

            pump.Complete();

            foreach (var workspace in OfficialStaging.Workspaces(root, includePreDownload: true))
                DurableFile.TryDeleteDirectory(workspace);
            store.Delete();
            InstallPaths.PruneTemporaryDirectory(root);

            if (IsEffectivelyEmpty(root) && kept == 0) DurableFile.TryDeleteDirectory(root);

            return new UninstallResult
            {
                Status = InstallStatus.Completed,
                FilesRemoved = removed,
                FilesPreserved = kept,
                BytesFreed = freed,
                UserDataPreserved = kept > 0,
            };
        }
        catch (Exception ex)
        {
            await store.SaveAsync(baseline with
            {
                Pending = null,
                LastResult = new OperationOutcome
                {
                    Operation = InstallOperation.Uninstall,
                    Status = ex is OperationCanceledException ? InstallStatus.Cancelled : InstallStatus.Failed,
                    At = DateTimeOffset.UtcNow,
                    Error = ex.Message,
                },
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        string[] EnumerateVictims()
        {
            if (manifest is null) return EnumerateRelativeFiles(root);

            return [.. manifest.Files.Select(static file => file.Path)
                .Concat([GameConfigReader.FileName, InstallPaths.InstalledManifestFileName,
                    "package_files", "verify_files", "verify_files.json"])
                .Where(relative => manifest.Contains(relative) || DurableFile.Exists(Path.Combine(root, relative)))
                .Distinct(StringComparer.OrdinalIgnoreCase)];
        }
    }

    private static bool IsPreserved(string relativePath, IReadOnlyList<string> prefixes)
    {
        if (prefixes.Count == 0) return false;

        foreach (var range in relativePath.AsSpan().Split('/'))
        {
            var segment = relativePath.AsSpan()[range];
            foreach (var prefix in prefixes)
            {
                if (segment.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        return false;
    }

    private static string[] EnumerateRelativeFiles(string root)
    {
        var io = LongPath.Io(root);
        if (!Directory.Exists(io)) return [];

        var entries = new FileSystemEnumerable<string>(io,
            (ref FileSystemEntry entry) => Path.GetRelativePath(io, entry.ToFullPath()).Replace('\\', '/'),
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            })
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !entry.Directory.SequenceEqual(io) ||
                !entry.FileName.Equals(InstallPaths.LauncherTemporaryDirectoryName, StringComparison.OrdinalIgnoreCase),
        };
        return [.. entries];
    }

    private sealed class FileTask(ManifestFile file, string stagedPath, string finalPath)
    {
        public ManifestFile File { get; } = file;
        public string StagedPath { get; } = stagedPath;
        public string FinalPath { get; } = finalPath;
        public FileAction Action { get; set; } = FileAction.Download;
        public PatchEntry? Patch { get; set; }

        public bool NeedsCopy { get; set; }

        public bool Verified { get; set; }

        public bool FromPackage { get; set; }
    }

    private readonly record struct DownloadTally(int Files, long Bytes, IReadOnlyList<StagedPackage> Packages);

    private readonly record struct StagedPackage(PackageEntry Entry, string StagedPath);

    private static async Task<FileTask[]> PlanInstallAsync(
        GameManifest manifest, string root, string staging, CancellationToken ct)
    {
        var tasks = new FileTask[manifest.Count];

        for (var i = 0; i < manifest.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = manifest.Files[i];

            var task = new FileTask(file, StagedPathFor(staging, file.Path), FinalPathFor(root, file.Path));

            if (await MatchesAsync(task.FinalPath, file, sizeOnly: false, ct).ConfigureAwait(false))
            {
                task.Action = FileAction.Skip;
                task.NeedsCopy = false;
            }
            else if (await MatchesAsync(task.StagedPath, file, sizeOnly: false, ct).ConfigureAwait(false))
            {
                task.Action = FileAction.Skip;
                task.NeedsCopy = true;
                task.Verified = true;
            }
            else
            {
                task.Action = FileAction.Download;
                task.NeedsCopy = true;
            }

            tasks[i] = task;
        }

        return tasks;
    }

    private async Task<DownloadTally> RunArchiveDownloadPhaseAsync(
        IReadOnlyList<PackageEntry> packages,
        Uri fileUrlPrefix,
        string staging,
        string? officialDownload,
        ProgressPump pump,
        CancellationToken ct)
    {
        if (packages.Count == 0)
            throw new InstallException("The full-install package list is empty.");

        var total = packages.Sum(static package => Math.Max(0, package.Size));
        pump.Begin(DownloadPhase.Download, total);

        var staged = new StagedPackage[packages.Count];
        var officialPartials = await OfficialStaging.ReadSdkPartialsAsync(officialDownload, ct).ConfigureAwait(false);
        var downloaded = 0;
        long bytes = 0;
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, _options.DownloadConcurrency),
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(Enumerable.Range(0, packages.Count), parallel, async (index, token) =>
        {
            var package = packages[index];
            var destination = Path.Combine(InstallPaths.PackagesDirectory(staging), SafeLeafName(package.Path));
            var source = package.Url ?? UrlOf(fileUrlPrefix, package.Path);

            if (!await MatchesAsync(destination, package.Md5, package.Size, token).ConfigureAwait(false))
            {
                var officialPartial = OfficialStaging.FindPartial(officialDownload, officialPartials,
                    Path.GetFileName(package.Path), package.Size, package.Md5);
                if (officialPartial is not null &&
                    await MatchesAsync(officialPartial, package.Md5, package.Size, token).ConfigureAwait(false))
                {
                    staged[index] = new StagedPackage(package, officialPartial);
                    pump.Add(package.Size, package.Path);
                    return;
                }

                var result = await _downloader.DownloadAsync(
                    new FileDownloadRequest
                    {
                        Source = source,
                        DestinationPath = destination,
                        ExpectedSize = package.Size,
                        ExpectedMd5 = package.Md5,
                        RelativePath = package.Path,
                        OfficialPartialPath = officialPartial,
                    },
                    pump.ByteSink(package.Path), token).ConfigureAwait(false);

                Interlocked.Increment(ref downloaded);
                Interlocked.Add(ref bytes, Math.Max(0, result.Size));
            }
            else
            {
                pump.Add(Math.Max(0, package.Size), package.Path);
            }

            staged[index] = new StagedPackage(package, destination);
        }).ConfigureAwait(false);

        pump.Complete();
        return new DownloadTally(downloaded, bytes, staged);
    }

    private static void AddFullPackageMetadataTasks(
        List<FileTask> tasks,
        string root,
        string staging)
    {
        var known = new HashSet<string>(
            tasks.Select(static task => task.File.Path),
            StringComparer.OrdinalIgnoreCase);
        var payload = InstallPaths.PayloadDirectory(staging);

        foreach (var relative in EnumerateRelativeFiles(payload))
        {
            if (known.Contains(relative) || IsFullPackageControlFile(relative) ||
                InstallPaths.IsBookkeeping(relative)) continue;
            if (!PathSafety.TryResolve(payload, relative, out var staged, out _, out _)) continue;
            if (!PathSafety.TryResolve(root, relative, out var target, out _, out _)) continue;
            var size = DurableFile.LengthOf(staged);
            if (size < 0) continue;

            tasks.Add(new FileTask(
                new ManifestFile
                {
                    Path = relative,
                    Size = size,
                    Section = ManifestSection.Move,
                },
                staged,
                target)
            {
                Action = FileAction.Download,
                NeedsCopy = true,
                Verified = true,
            });
        }
    }

    private static bool IsFullPackageControlFile(string relative)
    {
        var normalized = relative.Replace('\\', '/').Trim('/');
        return normalized.Equals("delete_files.txt", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("patch.json", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("vfs_files/vfs_patch/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<int> RunArchiveDecompressPhaseAsync(
        IReadOnlyList<StagedPackage> packages,
        IReadOnlyList<FileTask> tasks,
        string staging,
        long expectedExpandedSize,
        ProgressPump pump,
        CancellationToken ct)
    {
        var groups = GroupArchiveVolumes(packages);
        long total = 0;
        foreach (var group in groups)
        {
            try
            {
                total = checked(total + ArchiveExtractor.UncompressedSize(
                    [.. group.Select(static package => package.StagedPath)]));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                // 解压阶段仍会给出明确的归档错误；这里仅保留可用的进度回退值。
            }
        }

        if (total <= 0) total = Math.Max(0, expectedExpandedSize);
        pump.Begin(DownloadPhase.Decompress, total);

        var extracted = 0;
        foreach (var group in groups)
        {
            var report = await ArchiveExtractor.ExtractAsync(
                [.. group.Select(static package => package.StagedPath)],
                InstallPaths.PayloadDirectory(staging),
                _options.ZipSlipPolicy,
                new Progress<ArchiveEntryProgress>(entry => pump.Add(entry.EntrySize, entry.EntryName)),
                ct).ConfigureAwait(false);
            extracted += report.FilesWritten;
        }

        foreach (var task in tasks)
        {
            ct.ThrowIfCancellationRequested();
            if (!task.NeedsCopy || task.Action != FileAction.Download) continue;
            if (await MatchesAsync(task.StagedPath, task.File, sizeOnly: false, ct).ConfigureAwait(false))
                task.Verified = true;
        }

        pump.Complete();
        return extracted;
    }

    private static IReadOnlyList<StagedPackage>[] GroupArchiveVolumes(
        IReadOnlyList<StagedPackage> packages)
    {
        var groups = new Dictionary<string, List<StagedPackage>>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            var key = ArchiveGroupKey(package.Entry.Path);
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups.Add(key, group);
            }

            group.Add(package);
        }

        return [.. groups.Values
            .Select(static group => (IReadOnlyList<StagedPackage>)[.. group.OrderBy(package => ArchiveVolumeNumber(package.Entry.Path))])];
    }

    private static string ArchiveGroupKey(string path)
    {
        var slash = path.LastIndexOfAny(['/', '\\']);
        var dot = path.LastIndexOf('.');
        if (dot <= slash || !int.TryParse(path.AsSpan(dot + 1), out _)) return path;
        return path[..dot];
    }

    private static int ArchiveVolumeNumber(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot >= 0 && int.TryParse(path.AsSpan(dot + 1), out var number) ? number : 0;
    }

    private static async Task RunPackageCheckPhaseAsync(
        IReadOnlyList<StagedPackage> packages,
        ProgressPump pump,
        CancellationToken ct)
    {
        pump.Begin(DownloadPhase.Check, packages.Sum(static package => Math.Max(0, package.Entry.Size)));

        foreach (var package in packages)
        {
            ct.ThrowIfCancellationRequested();
            if (!await MatchesAsync(
                    package.StagedPath,
                    package.Entry.Md5,
                    package.Entry.Size,
                    ct).ConfigureAwait(false))
            {
                throw new InstallException(
                    $"Downloaded package '{package.Entry.Path}' does not match its size or MD5.");
            }

            pump.Add(Math.Max(0, package.Entry.Size), package.Entry.Path);
        }

        pump.Complete();
    }

    private static FileTask[] BuildTasksFromPlan(UpdatePlan plan, string root, string staging)
    {
        var stagedAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finalAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return
        [
            .. plan.Files
                .Where(f => f.Action is FileAction.Download or FileAction.Patch or FileAction.Skip)
                .Select(f => new FileTask(
                    f.File,
                    StagedPathFor(staging, f.File.Path, stagedAncestors),
                    FinalPathFor(root, f.File.Path, finalAncestors))
                {
                    Action = f.Action,
                    Patch = f.Patch,
                    NeedsCopy = f.Action != FileAction.Skip,
                }),
        ];
    }

    private async Task<DownloadTally> RunDownloadPhaseAsync(
        IReadOnlyList<FileTask> tasks,
        IReadOnlyList<PackageEntry> packages,
        Uri fileUrlPrefix,
        string staging,
        ProgressPump pump,
        CancellationToken ct,
        Uri? patchUrlPrefix = null)
    {
        var deltas = tasks.Where(t => t.Action == FileAction.Patch && t.Patch is not null).ToArray();

        var declared = Coverage(packages.Where(p => p.Contains is not null).SelectMany(p => p.Contains!));
        MarkCovered(tasks, declared);

        var total = packages.Sum(p => p.Size)
                    + tasks.Where(t => t.Action == FileAction.Download && !t.FromPackage).Sum(t => t.File.Size)
                    + deltas.Sum(t => t.Patch!.PatchSize);

        pump.Begin(DownloadPhase.Download, total);

        var staged = new List<StagedPackage>(packages.Count);
        var files = 0;
        long bytes = 0;

        foreach (var package in packages)
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(InstallPaths.PackagesDirectory(staging), SafeLeafName(package.Path));

            if (!await MatchesAsync(destination, package.Md5, package.Size, ct).ConfigureAwait(false))
            {
                await _downloader.DownloadAsync(
                    new FileDownloadRequest
                    {
                        Source = package.Url ?? UrlOf(fileUrlPrefix, package.Path),
                        DestinationPath = destination,
                        ExpectedSize = package.Size,
                        ExpectedMd5 = package.Md5,
                        RelativePath = package.Path,
                    },
                    pump.ByteSink(package.Path), ct).ConfigureAwait(false);

                files++;
                bytes += Math.Max(0, DurableFile.LengthOf(destination));
            }
            else
            {
                pump.Add(package.Size, package.Path);
            }

            staged.Add(new StagedPackage(package, destination));

            if (package.Contains is null)
            {
                MarkCovered(tasks, Coverage(ArchiveExtractor.ListFiles(destination)));
                pump.SetTotal(packages.Sum(p => p.Size)
                              + tasks.Where(t => t.Action == FileAction.Download && !t.FromPackage).Sum(t => t.File.Size)
                              + deltas.Sum(t => t.Patch!.PatchSize));
            }
        }

        var fullFiles = tasks.Where(t => t.Action == FileAction.Download && !t.FromPackage).ToArray();

        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, _options.DownloadConcurrency),
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(fullFiles, parallel, async (task, token) =>
        {
            var result = await _downloader.DownloadAsync(
                new FileDownloadRequest
                {
                    Source = UrlOf(fileUrlPrefix, task.File.Path),
                    DestinationPath = task.StagedPath,
                    ExpectedSize = task.File.Size,
                    ExpectedMd5 = task.File.Md5,
                    RelativePath = task.File.Path,
                },
                pump.ByteSink(task.File.Path), token).ConfigureAwait(false);

            Interlocked.Increment(ref files);
            Interlocked.Add(ref bytes, Math.Max(0, result.Size));

            if (_options.TrustDownloaderHash && result.Md5 is not null &&
                string.Equals(result.Md5, task.File.Md5, StringComparison.Ordinal))
            {
                task.Verified = true;
            }
        }).ConfigureAwait(false);

        if (deltas.Length > 0)
        {
            var prefix = patchUrlPrefix ?? throw new InstallException(
                "The update plan wants to apply deltas but no PatchUrlPrefix was supplied.");

            await Parallel.ForEachAsync(deltas, parallel, async (task, token) =>
            {
                var destination = DeltaPathFor(staging, task.File.Path);
                await _downloader.DownloadAsync(
                    new FileDownloadRequest
                    {
                        Source = UrlOf(prefix, task.Patch!.PatchPath),
                        DestinationPath = destination,
                        ExpectedSize = task.Patch.PatchSize,
                        RelativePath = task.Patch.PatchPath,
                    },
                    pump.ByteSink(task.Patch.PatchPath), token).ConfigureAwait(false);

                Interlocked.Increment(ref files);
                Interlocked.Add(ref bytes, Math.Max(0, DurableFile.LengthOf(destination)));
            }).ConfigureAwait(false);
        }

        pump.Complete();
        return new DownloadTally(files, bytes, staged);
    }

    private static HashSet<string> Coverage(IEnumerable<string> entryNames)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in entryNames)
        {
            if (PathSafety.TryNormalise(name, out var normalised, out _)) set.Add(normalised);
        }

        return set;
    }

    private static void MarkCovered(IReadOnlyList<FileTask> tasks, HashSet<string> covered)
    {
        if (covered.Count == 0) return;

        foreach (var task in tasks)
        {
            if (task.Action == FileAction.Download && covered.Contains(task.File.Path)) task.FromPackage = true;
        }
    }

    private async Task RunCheckPhaseAsync(
        IReadOnlyList<FileTask> tasks,
        IReadOnlyList<StagedPackage> packages,
        Uri fileUrlPrefix,
        ProgressPump pump,
        CancellationToken ct)
    {
        var subjects = tasks
            .Where(t => t.NeedsCopy && !t.FromPackage && t.Action != FileAction.Patch)
            .ToArray();

        pump.Begin(DownloadPhase.Check, subjects.Sum(t => t.File.Size) + packages.Sum(p => p.Entry.Size));

        var failures = new ConcurrentBag<string>();

        foreach (var package in packages)
        {
            ct.ThrowIfCancellationRequested();
            if (!await MatchesAsync(package.StagedPath, package.Entry.Md5, package.Entry.Size, ct).ConfigureAwait(false))
                failures.Add($"{package.Entry.Path}: downloaded archive does not match the manifest");

            pump.Add(package.Entry.Size, package.Entry.Path);
        }

        await Parallel.ForEachAsync(
            subjects,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.HashConcurrency), CancellationToken = ct },
            async (task, token) =>
            {
                if (task.Verified) { pump.Add(task.File.Size, task.File.Path); return; }

                if (await CheckStagedAsync(task, pump, token).ConfigureAwait(false)) return;

                DurableFile.TryDelete(task.StagedPath);
                try
                {
                    await _downloader.DownloadAsync(
                        new FileDownloadRequest
                        {
                            Source = UrlOf(fileUrlPrefix, task.File.Path),
                            DestinationPath = task.StagedPath,
                            ExpectedSize = task.File.Size,
                            ExpectedMd5 = task.File.Md5,
                            AllowResume = false,
                            RelativePath = task.File.Path,
                        },
                        null, token).ConfigureAwait(false);
                }
                catch (FileDownloadException ex)
                {
                    failures.Add($"{task.File.Path}: {ex.Message}");
                    return;
                }

                if (!await CheckStagedAsync(task, pump, token).ConfigureAwait(false))
                    failures.Add($"{task.File.Path}: staged content does not match the manifest hash");
            }).ConfigureAwait(false);

        pump.Complete();

        if (!failures.IsEmpty)
        {
            throw new InstallException(
                "Downloaded content failed verification:" + Environment.NewLine +
                string.Join(Environment.NewLine, failures.Order(StringComparer.Ordinal)));
        }
    }

    private static async Task<bool> CheckStagedAsync(FileTask task, ProgressPump pump, CancellationToken ct)
    {
        var size = DurableFile.LengthOf(task.StagedPath);
        if (size != task.File.Size) return false;

        if (!task.File.HasHash)
        {
            task.Verified = true;
            pump.Add(size, task.File.Path);
            return true;
        }

        var actual = await DurableFile
            .TryComputeMd5Async(task.StagedPath, pump.ByteSink(task.File.Path), ct)
            .ConfigureAwait(false);

        if (!string.Equals(actual, task.File.Md5, StringComparison.Ordinal)) return false;

        task.Verified = true;
        return true;
    }

    private async Task<int> RunDecompressPhaseAsync(
        IReadOnlyList<StagedPackage> packages,
        IReadOnlyList<FileTask> tasks,
        string staging,
        ProgressPump pump,
        CancellationToken ct)
    {
        var payload = InstallPaths.PayloadDirectory(staging);
        long total = 0;
        foreach (var package in packages) total += UncompressedSizeOf(package.StagedPath);

        pump.Begin(DownloadPhase.Decompress, total);

        var extracted = 0;
        foreach (var package in packages)
        {
            ct.ThrowIfCancellationRequested();
            var report = await ArchiveExtractor.ExtractAsync(
                package.StagedPath, payload, _options.ZipSlipPolicy,
                new Progress<ArchiveEntryProgress>(p => pump.Add(p.EntrySize, p.EntryName)), ct).ConfigureAwait(false);

            extracted += report.FilesWritten;
        }

        var failures = new List<string>();
        foreach (var task in tasks.Where(t => t.FromPackage))
        {
            ct.ThrowIfCancellationRequested();
            if (await MatchesAsync(task.StagedPath, task.File, sizeOnly: false, ct).ConfigureAwait(false))
                task.Verified = true;
            else
                failures.Add($"{task.File.Path}: extracted content does not match the manifest");
        }

        pump.Complete();

        if (failures.Count > 0)
        {
            throw new InstallException(
                "Extracted content failed verification:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
        }

        return extracted;
    }

    private async Task<int> ApplyPatchesAsync(
        IReadOnlyList<FileTask> tasks, Uri fileUrlPrefix, string staging,
        ProgressPump pump, CancellationToken ct)
    {
        var subjects = tasks.Where(t => t.Action == FileAction.Patch && t.Patch is not null).ToArray();
        if (subjects.Length == 0) return 0;

        pump.Begin(DownloadPhase.Decompress, subjects.Sum(t => t.File.Size));
        var applied = 0;

        foreach (var task in subjects)
        {
            ct.ThrowIfCancellationRequested();

            var descriptor = new PatchDescriptor
            {
                RelativePath = task.File.Path,
                BasePath = task.FinalPath,
                PatchPath = DeltaPathFor(staging, task.File.Path),
                BaseMd5 = task.Patch!.BaseMd5,
                BaseSize = task.Patch.BaseSize,
                TargetMd5 = task.File.Md5,
                TargetSize = task.File.Size,
                PatchSize = task.Patch.PatchSize,
                DiffType = task.Patch.DiffType,
            };

            var result = await _patchApplier
                .ApplyAsync(descriptor, task.StagedPath, pump.ByteSink(task.File.Path), ct)
                .ConfigureAwait(false);

            var ok = result.Applied &&
                     await MatchesAsync(task.StagedPath, task.File, sizeOnly: false, ct).ConfigureAwait(false);

            if (ok)
            {
                applied++;
                task.Verified = true;
                continue;
            }

            DurableFile.TryDelete(task.StagedPath);

            await _downloader.DownloadAsync(
                new FileDownloadRequest
                {
                    Source = UrlOf(fileUrlPrefix, task.File.Path),
                    DestinationPath = task.StagedPath,
                    ExpectedSize = task.File.Size,
                    ExpectedMd5 = task.File.Md5,
                    AllowResume = false,
                    RelativePath = task.File.Path,
                },
                pump.ByteSink(task.File.Path), ct).ConfigureAwait(false);

            if (!await MatchesAsync(task.StagedPath, task.File, sizeOnly: false, ct).ConfigureAwait(false))
            {
                throw new InstallException(
                    $"'{task.File.Path}' could not be patched ({result.Reason}) and the full file did not verify either.");
            }

            task.Verified = true;
        }

        pump.Complete();
        return applied;
    }

    private static async Task<int> RunCopyPhaseAsync(
        IReadOnlyList<FileTask> tasks,
        string[] removals,
        InstallJournal journal,
        ProgressPump pump,
        Action<InstallFaultPoint, string?>? faultHook,
        CancellationToken ct)
    {
        var subjects = tasks.Where(t => t.NeedsCopy).ToArray();
        pump.Begin(DownloadPhase.Copy, subjects.Length + removals.Length);

        var placed = 0;
        foreach (var task in subjects)
        {
            ct.ThrowIfCancellationRequested();

            if (!DurableFile.Exists(task.StagedPath))
                throw new InstallException($"Staged file for '{task.File.Path}' vanished before it could be placed.");

            await journal.PlaceAsync(task.File.Path, task.StagedPath, ct).ConfigureAwait(false);
            placed++;
            faultHook?.Invoke(InstallFaultPoint.FilePlaced, task.File.Path);
            pump.Add(1, task.File.Path);
        }

        foreach (var relative in removals)
        {
            ct.ThrowIfCancellationRequested();
            await journal.RemoveAsync(relative, ct).ConfigureAwait(false);
            pump.Add(1, relative);
        }

        pump.Complete();
        return placed;
    }

    private static async Task CommitAsync(
        InstallStateStore store,
        InstallStateDocument baseline,
        InstallJournal journal,
        GameManifest manifest,
        string? version,
        string staging,
        InstallOperation operation,
        CancellationToken ct)
    {
        var bytes = manifest.OfficialBytes;
        var manifestPath = InstallPaths.InstalledManifestFile(store.InstallRoot);
        if (bytes.IsEmpty && (!DurableFile.Exists(manifestPath) ||
            await LoadInstalledManifestAsync(store.InstallRoot, ct).ConfigureAwait(false) is not null))
        {
            // 通用 SDK 调用者可能只有文件列表。按官方 game_files 的逐行格式落盘。
            using var entries = new MemoryStream();
            foreach (var file in manifest.Files)
            {
                JsonSerializer.Serialize(entries, new ManifestEntry
                {
                    Path = file.Path,
                    Md5 = file.Md5,
                    Size = file.Size,
                }, GameContentJsonContext.Default.ManifestEntry);
                entries.WriteByte((byte)'\n');
            }
            bytes = ManifestCrypto.Encrypt(entries.GetBuffer().AsSpan(0, (int)entries.Length));
        }
        if (!bytes.IsEmpty)
        {
            var stagedManifest = Path.Combine(staging, "commit", InstallPaths.InstalledManifestFileName);
            await DurableFile.WriteAllBytesAtomicAsync(stagedManifest, bytes, ct).ConfigureAwait(false);
            await journal.PlaceAsync(InstallPaths.InstalledManifestFileName, stagedManifest, ct).ConfigureAwait(false);
        }

        // 服务器随游戏文件发布 config.ini；版本只有在对应配置落盘后才能提交。
        if (!manifest.OfficialBytes.IsEmpty && manifest.Find(GameConfigReader.FileName) is not null)
        {
            var config = await GameConfigReader.TryReadAsync(store.InstallRoot, ct).ConfigureAwait(false);
            if (config is null || config.Version != version)
                throw new InstallException("The installed config.ini does not match the target version.");
        }

        await store.SaveAsync(baseline with
        {
            Version = version,
            InstalledAt = DateTimeOffset.UtcNow,
            FileCount = manifest.Count,
            TotalSize = manifest.TotalSize,
            Pending = null,
            LastResult = new OperationOutcome
            {
                Operation = operation,
                Status = InstallStatus.Completed,
                At = DateTimeOffset.UtcNow,
                Version = version,
            },
        }, ct).ConfigureAwait(false);

        await journal.CommitAsync().ConfigureAwait(false);
        DurableFile.TryDeleteDirectory(staging);
    }

    private static async Task AbortAsync(
        InstallStateStore store,
        InstallStateDocument baseline,
        InstallJournal journal,
        string root,
        InstallOperation operation,
        Exception cause)
    {
        var cancelled = cause is OperationCanceledException;
        var rollbackComplete = false;

        try
        {
            var unwind = await InstallJournal
                .TryUnwindAsync(root, journal.Records, CancellationToken.None)
                .ConfigureAwait(false);
            rollbackComplete = unwind.IsComplete;
            if (rollbackComplete) await journal.CommitAsync().ConfigureAwait(false);
        }
        catch (IOException) {   }
        catch (UnauthorizedAccessException) { }

        try
        {
            await store.SaveAsync(baseline with
            {
                Pending = rollbackComplete ? null : baseline.Pending,
                LastResult = new OperationOutcome
                {
                    Operation = operation,
                    Status = cancelled ? InstallStatus.Cancelled : InstallStatus.Failed,
                    At = DateTimeOffset.UtcNow,
                    Version = baseline.Version,
                    Error = cancelled ? "cancelled" : cause.Message,
                },
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Preflight(string staging, string root, long payloadBytes)
    {
        var plan = DiskSpace.Plan(staging, root, payloadBytes);
        if (!plan.IsSufficient && _options.EnforceDiskSpace) throw new InsufficientDiskSpaceException(plan);
    }

    private static void RequireCleanManifest(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Rejected.Count == 0) return;

        var sample = string.Join(", ", manifest.Rejected.Take(5).Select(r => $"'{r.Path}' ({r.Reason})"));
        throw new InstallException(
            $"The manifest contains {manifest.Rejected.Count} unusable path(s) and will not be installed: {sample}");
    }

    private static void RequireResumableOrClean(
        string root, InstallStateDocument? state, InstallOperation operation, string? version)
    {
        if (state?.Pending is not { } pending) return;

        var sameWork = pending.Operation == operation &&
                       string.Equals(pending.TargetVersion, version, StringComparison.Ordinal);
        // 有日志的更新/修复没有事务级续作语义，必须先恢复，否则新日志会覆盖旧备份。
        if (sameWork && !pending.Journalled) return;

        var (condition, recommended) = pending.Operation switch
        {
            InstallOperation.Install => (InstallCondition.InterruptedInstall, RecoveryAction.Discard),
            InstallOperation.Update => (InstallCondition.InterruptedUpdate, RecoveryAction.RollBack),
            InstallOperation.Repair => (InstallCondition.InterruptedRepair, RecoveryAction.RollBack),
            InstallOperation.Uninstall => (InstallCondition.InterruptedUninstall, RecoveryAction.Resume),
            _ => (InstallCondition.Installed, RecoveryAction.None),
        };

        throw new InstallRecoveryRequiredException(new InstallInspection
        {
            InstallRoot = root,
            Condition = condition,
            Recommended = recommended,
            State = state,
        });
    }

    private static bool IsEffectivelyEmpty(string root)
    {
        var io = LongPath.Io(root);
        if (!Directory.Exists(io)) return true;

        foreach (var entry in Directory.EnumerateFileSystemEntries(io))
        {
            if (InstallPaths.IsBookkeeping(Path.GetFileName(entry)) && InstallPaths.HasOnlyOwnedState(entry))
                continue;
            if (Directory.Exists(entry) && !Directory.EnumerateFileSystemEntries(entry).Any()) continue;
            return false;
        }

        return true;
    }

    private static Task<bool> MatchesAsync(string path, ManifestFile file, bool sizeOnly, CancellationToken ct) =>
        MatchesAsync(path, sizeOnly ? null : file.Md5, file.Size, ct);

    private static async Task<bool> MatchesAsync(string path, string? md5, long size, CancellationToken ct)
    {
        if (DurableFile.LengthOf(path) != size) return false;
        if (md5 is not { Length: 32 }) return true;

        var actual = await DurableFile.TryComputeMd5Async(path, null, ct).ConfigureAwait(false);
        return string.Equals(actual, md5, StringComparison.Ordinal);
    }

    private async Task<bool> CanUsePatchAsync(
        string installed, ManifestFile target, PatchEntry patch, CancellationToken ct)
    {
        if (patch.DiffType <= 0) return false;
        if (!DurableFile.Exists(installed)) return false;
        if (patch.BaseSize > 0 && DurableFile.LengthOf(installed) != patch.BaseSize) return false;

        var descriptor = new PatchDescriptor
        {
            RelativePath = target.Path,
            BasePath = installed,
            PatchPath = "",
            BaseMd5 = patch.BaseMd5,
            BaseSize = patch.BaseSize,
            TargetMd5 = target.Md5,
            TargetSize = target.Size,
            PatchSize = patch.PatchSize,
            DiffType = patch.DiffType,
        };

        if (!_patchApplier.CanApply(descriptor)) return false;

        if (patch.BaseMd5 is { Length: 32 })
        {
            var actual = await DurableFile.TryComputeMd5Async(installed, null, ct).ConfigureAwait(false);
            if (!string.Equals(actual, patch.BaseMd5, StringComparison.Ordinal)) return false;
        }

        return true;
    }

    internal static async Task<GameManifest?> LoadInstalledManifestAsync(string root, CancellationToken ct)
    {
        var path = InstallPaths.InstalledManifestFile(root);
        if (!DurableFile.Exists(path)) return null;

        try
        {
            await using var stream = DurableFile.OpenRead(path);
            if (stream.Length is <= 0 or > ManifestCrypto.MaxManifestBytes) return null;
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (ManifestCrypto.TryReadManifest(bytes) is not { Count: > 0, Rejected.Count: 0 } manifest) return null;
            // 包内清单里的自引用指向打包时的副本，实际清单不参与自己的校验。
            return ManifestParser.FromFiles(manifest.Files.Where(static file =>
                !string.Equals(file.Path, InstallPaths.InstalledManifestFileName, StringComparison.OrdinalIgnoreCase)));
        }
        catch (ManifestFormatException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string StagedPathFor(
        string staging, string relativePath, HashSet<string>? checkedAncestors = null)
    {
        if (!PathSafety.TryResolve(
                InstallPaths.PayloadDirectory(staging), relativePath, out var full, out _, out var reason,
                checkedAncestors))
            throw new InstallException($"Unusable manifest path '{relativePath}' ({reason}).");
        return full;
    }

    private static string FinalPathFor(
        string root, string relativePath, HashSet<string>? checkedAncestors = null)
    {
        if (!PathSafety.TryResolve(root, relativePath, out var full, out _, out var reason, checkedAncestors))
            throw new InstallException($"Unusable manifest path '{relativePath}' ({reason}).");
        return full;
    }

    private static string DeltaPathFor(string staging, string relativePath) =>
        Path.Combine(InstallPaths.PatchesDirectory(staging), SafeLeafName(relativePath) + ".patch");

    private static string SafeLeafName(string relativePath)
    {
        var flat = relativePath.Replace('/', '_').Replace('\\', '_');
        return flat.Length <= 120 ? flat : string.Concat(flat.AsSpan(flat.Length - 96), "_", HashTag(relativePath));
    }

    private static string HashTag(string value)
    {
        var hash = 0xCBF29CE484222325UL;
        foreach (var c in value)
        {
            hash ^= c;
            hash *= 0x100000001B3UL;
        }

        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static long UncompressedSizeOf(string archivePath)
    {
        try
        {
            using var stream = new FileStream(
                LongPath.Io(archivePath), FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.None);
            using var archive = new System.IO.Compression.ZipArchive(
                stream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true, DurableFile.Utf8NoBom);
            return archive.Entries.Sum(e => e.Length);
        }
        catch (IOException) { return 0; }
        catch (InvalidDataException) { return 0; }
    }

    internal static Uri UrlOf(Uri prefix, string relativePath)
    {
        var b = prefix.AbsoluteUri;
        if (!b.EndsWith('/')) b += "/";
        var escaped = string.Join('/', relativePath.Split('/').Select(Uri.EscapeDataString));
        return new Uri(b + escaped, UriKind.Absolute);
    }

    private void Fault(InstallFaultPoint point, string? detail) => FaultHook?.Invoke(point, detail);

    private void RaiseProgress(InstallProgress progress) => ProgressChanged?.Invoke(this, progress);

    private sealed class ProgressPump(
        GameInstaller owner, IProgress<InstallProgress>? sink, InstallOperation operation, TimeSpan interval)
    {
        private readonly Lock _gate = new();
        private DownloadPhase _phase;
        private long _total;
        private long _value;
        private long _bytesRead;
        private long _phaseStart;
        private long _lastEmit;
        private string? _currentFile;

        public void Begin(DownloadPhase phase, long total)
        {
            lock (_gate)
            {
                _phase = phase;
                _total = total;
                _value = 0;
                _bytesRead = 0;
                _currentFile = null;
                _phaseStart = Stopwatch.GetTimestamp();
                _lastEmit = 0;
            }

            Emit();
        }

        public void SetTotal(long total)
        {
            lock (_gate) _total = total;
            Emit();
        }

        public void Add(long delta, string? currentFile = null) => Advance(delta, 0, currentFile);

        private void Advance(long delta, long bytesRead, string? currentFile)
        {
            bool due;
            lock (_gate)
            {
                _value += delta;
                _bytesRead += bytesRead;
                if (currentFile is not null) _currentFile = currentFile;
                var now = Stopwatch.GetTimestamp();
                due = Stopwatch.GetElapsedTime(_lastEmit == 0 ? _phaseStart : _lastEmit, now) >= interval;
                if (due) _lastEmit = now;
            }

            if (due) Emit();
        }

        public void Complete()
        {
            lock (_gate)
            {
                if (_total > 0) _value = _total;
                _currentFile = null;
            }

            Emit();
        }

        public IProgress<long> ByteSink(string? currentFile) =>
            new ByteProgress(this, currentFile, InstallPhases.UnitFor(_phase) == ProgressUnit.Bytes);

        private void Emit()
        {
            InstallProgress snapshot;
            lock (_gate)
            {
                var elapsed = Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds;
                var isBytes = InstallPhases.UnitFor(_phase) == ProgressUnit.Bytes;
                var transferred = isBytes ? _value : _bytesRead;
                double? speed = elapsed > 0 && transferred > 0 ? transferred / elapsed : null;
                double? remaining = isBytes && speed is > 0 && _total > _value ? (_total - _value) / speed : null;

                snapshot = new InstallProgress
                {
                    Operation = operation,
                    Phase = _phase,
                    Value = _value,
                    Total = _total,
                    CurrentFile = _currentFile,
                    BytesPerSecond = speed,
                    SecondsRemaining = remaining,
                };
            }

            sink?.Report(snapshot);
            owner.RaiseProgress(snapshot);
        }

        private sealed class ByteProgress(ProgressPump pump, string? file, bool countsBytes) : IProgress<long>
        {
            public void Report(long value)
            {
                if (countsBytes) pump.Add(value, file);
                else pump.Advance(0, value, file);
            }
        }
    }
}

internal enum InstallFaultPoint
{
    PendingWritten,
    DownloadComplete,
    CheckComplete,
    DecompressComplete,

    FilePlaced,

    BeforeCommit,
}
