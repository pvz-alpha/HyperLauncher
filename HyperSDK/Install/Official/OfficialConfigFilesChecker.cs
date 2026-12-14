using System.Globalization;

namespace HyperSDK.Install;

/// <summary>
/// 对应官方 1.7.3 CGameConfigFilesChecker / CGameConfigFilesReader 的配置文件类型枚举。
/// 仅涵盖清单与补丁配置文件，不包含用户设置或 config.ini。
/// </summary>
internal enum OfficialConfigFileType
{
    GameFiles = 1,
    NewGameFiles = 2,
    VerifyFiles = 3,
    PatchJsonFile = 4,
}

/// <summary>
/// 对应官方 1.7.3 E_CheckConfigFilesFinishedReason（0x1403627E0 / 0x140363010 / 0x140363E60）。
/// </summary>
internal enum OfficialConfigCheckReason
{
    InvalidInput = 0,
    Success = 1,
    Stopped = 2,
    DownloadFailed = 8,
    ApplyFailed = 9,
}

internal sealed record OfficialConfigFileSpec
{
    public required OfficialConfigFileType Type { get; init; }

    public required string TargetPath { get; init; }

    public required Uri DownloadUrl { get; init; }

    public string? ServerMd5 { get; init; }

    /// <summary>可选文件名覆盖；为空时取 TargetPath 的文件名。</summary>
    public string? FileName { get; init; }

    /// <summary>可选下载暂存文件名覆盖；为空时按官方 run() 规则初始化为 &lt;FileName&gt;_dl_tmp。</summary>
    public string? DownloadFileName { get; init; }
}

internal sealed record OfficialConfigCheckResult(
    bool Succeeded,
    OfficialConfigCheckReason Reason,
    int DownloadedFiles,
    long DownloadedBytes,
    int AppliedFiles,
    int SkippedFiles,
    int RolledBackFiles,
    string? Error = null);

internal interface IOfficialConfigFileOps
{
    bool Exists(string path);

    /// <summary>对应官方 sub_14007B1A0（MoveFileW，不覆盖已存在目标，失败时自动带 \\?\ 长路径重试）。</summary>
    bool TryMoveNoOverwrite(string source, string destination);

    /// <summary>对应官方 sub_1402CF330（不存在返回 true，存在时删除文件）。</summary>
    bool Delete(string path);

    Task<string?> ComputeMd5Async(string path, CancellationToken ct);
}

/// <summary>
/// 严格按官方 1.7.3 CGameConfigFilesChecker（0x1403620A0 / 0x140368080 / 0x140365DE0 / 0x140366270 /
/// 0x140364EA0 / 0x1403627E0 / 0x140363E60 / 0x1403668E0 / 0x140365AF0 / 0x140364A30）与
/// QtExtFileListDownload（0x14043F550 / 0x14043FBC0 / 0x140440230）及 QtExtFileDownload（0x1402DE740 /
/// 0x1402DDB60 / 0x1402DE4D0）的过程实现：
/// 1) 逐项按 MD5 判定是否需要下载，并为需下载项准备 *_dl_tmp（碰撞时依次尝试 _1.._99）；
/// 2) 顺序下载所有需下载项到 *.part，单项失败自动重试最多 3 次，下载成功重命名为 *_dl_tmp；
///    若停止或下载失败，通过 _CleanupDownloadTmpFiles 清理整组 *_dl_tmp 与 *.part 且不触碰目标；
/// 3) 整组下载完成后同步进入 _ApplyDownloadedFiles：逐项将旧目标改名为 &lt;dest&gt;_&lt;localTs&gt;_bak 后移入新文件；
///    单文件移入失败时立刻恢复其 _bak，并触发前序已应用项的严格逆序回滚（先删新目标，删不掉则
///    _MoveAside 移走为 &lt;dest&gt;_&lt;localTs&gt;_aside[_1..99]，仅在目标腾空后恢复 _bak，否则保留 _bak），
///    回滚结束后清理整组 *_dl_tmp 与 *.part；
/// 4) 整组应用成功后删除所有 _bak。
/// </summary>
internal static class OfficialConfigFilesChecker
{
    internal const int MaxTempCollisionAttempts = 100;
    internal const int MaxAsideCollisionAttempts = 100;
    internal const int MaxDownloadRetries = 3;
    private const int MaxPartCleanupRenameAttempts = 100;

    private static readonly IOfficialConfigFileOps DefaultOps = new OsFileOps();

    internal static async Task<OfficialConfigCheckResult> EnsureConfigFilesAsync(
        IReadOnlyList<OfficialConfigFileSpec> specs,
        IFileDownloader downloader,
        CancellationToken ct,
        IOfficialConfigFileOps? fileOps = null,
        Func<DateTime>? localClock = null)
    {
        var result = await CheckConfigFilesAsync(specs, downloader, ct, fileOps, localClock).ConfigureAwait(false);
        if (result.Succeeded) return result;
        if (result.Reason == OfficialConfigCheckReason.Stopped)
            throw new OperationCanceledException(result.Error ?? "Official config file check was stopped.", ct);

        throw new InstallException(
            result.Error ?? $"Official config file check failed with reason {(int)result.Reason} ({result.Reason}).");
    }

    internal static async Task<OfficialConfigCheckResult> CheckConfigFilesAsync(
        IReadOnlyList<OfficialConfigFileSpec> specs,
        IFileDownloader downloader,
        CancellationToken ct,
        IOfficialConfigFileOps? fileOps = null,
        Func<DateTime>? localClock = null)
    {
        ArgumentNullException.ThrowIfNull(specs);
        ArgumentNullException.ThrowIfNull(downloader);

        if (specs.Count == 0)
        {
            return new OfficialConfigCheckResult(
                Succeeded: false,
                Reason: OfficialConfigCheckReason.InvalidInput,
                DownloadedFiles: 0,
                DownloadedBytes: 0,
                AppliedFiles: 0,
                SkippedFiles: 0,
                RolledBackFiles: 0,
                Error: "vecInfo is empty");
        }

        var ops = fileOps ?? DefaultOps;
        var clock = localClock ?? (() => DateTime.Now);

        // 阶段 1：CGameConfigFilesChecker::run（0x140368080）
        var items = new List<CheckItemState>(specs.Count);
        var anyNeedDownload = false;
        var skipped = 0;

        foreach (var spec in specs)
        {
            if (ct.IsCancellationRequested)
            {
                return StoppedResult(0, 0, skipped);
            }

            var targetPath = NormalizeTargetPath(spec.TargetPath);
            var saveDir = Path.GetDirectoryName(targetPath) ?? "";
            var fileName = !string.IsNullOrEmpty(spec.FileName)
                ? spec.FileName
                : Path.GetFileName(targetPath);

            if (!OfficialStaging.IsLeaf(fileName))
                throw new InstallException($"Unsafe official config file name '{spec.TargetPath}'.");

            var downloadFileName = spec.DownloadFileName ?? "";
            if (downloadFileName.Length == 0 && fileName.Length != 0)
                downloadFileName = fileName + "_dl_tmp";

            var (needDownload, stoppedDuringCheck) = await NeedDownloadConfigFileAsync(
                targetPath, spec.ServerMd5, ops, ct).ConfigureAwait(false);

            if (stoppedDuringCheck || ct.IsCancellationRequested)
                return StoppedResult(0, 0, skipped);

            if (needDownload)
            {
                downloadFileName = PrepareDownloadFileName(saveDir, downloadFileName, ops);
                anyNeedDownload = true;
            }
            else
            {
                skipped++;
            }

            items.Add(new CheckItemState(spec, targetPath, saveDir, downloadFileName, needDownload));
        }

        // 对应 OnMd5CheckFinished（0x140363010）：若全部匹配则直接成功返回，无需下载与替换。
        if (ct.IsCancellationRequested)
            return StoppedResult(0, 0, skipped);

        if (!anyNeedDownload)
        {
            return new OfficialConfigCheckResult(
                Succeeded: true,
                Reason: OfficialConfigCheckReason.Success,
                DownloadedFiles: 0,
                DownloadedBytes: 0,
                AppliedFiles: 0,
                SkippedFiles: skipped,
                RolledBackFiles: 0);
        }

        // 阶段 2：_DownloadConfigFiles（0x140364EA0）→ QtExtFileListDownload（0x14043F940 / 0x14043FBC0）
        //       → QtExtFileDownload（0x1402DE740 / 0x1402DDB60 / 0x1402DE4D0）
        var downloadTasks = items.Where(static item => item.NeedDownload).ToList();
        if (downloadTasks.Count == 0)
        {
            return new OfficialConfigCheckResult(
                Succeeded: false,
                Reason: OfficialConfigCheckReason.DownloadFailed,
                DownloadedFiles: 0,
                DownloadedBytes: 0,
                AppliedFiles: 0,
                SkippedFiles: skipped,
                RolledBackFiles: 0,
                Error: "empty task");
        }

        var downloadedFiles = 0;
        long downloadedBytes = 0;
        var downloadSucceeded = true;
        var stopped = false;
        string? downloadError = null;

        foreach (var item in downloadTasks)
        {
            if (ct.IsCancellationRequested)
            {
                stopped = true;
                downloadSucceeded = false;
                break;
            }

            var tempPath = BuildDownloadFilePath(item.SaveDirectory, item.DownloadFileName);
            var partPath = tempPath + ".part";
            var itemSucceeded = false;

            for (var retry = 0; retry <= MaxDownloadRetries; retry++)
            {
                if (ct.IsCancellationRequested)
                {
                    stopped = true;
                    break;
                }

                // 对应 QtExtFileDownload::_Download（0x1402DE740）开头的 sub_1402DE4D0 清理旧文件与 .part。
                CleanupSingleDownloadFiles(tempPath, partPath, ops);

                if (item.SaveDirectory.Length > 0)
                    DurableFile.EnsureDirectory(item.SaveDirectory);

                try
                {
                    // 对应 QtExtFileDownload：直接写入 <downloadFileName>.part（CREATE_ALWAYS，无断点续传，不做内部 MD5 拒绝）。
                    var downloaded = await downloader.DownloadAsync(
                        new FileDownloadRequest
                        {
                            Source = item.Spec.DownloadUrl,
                            DestinationPath = partPath,
                            ExpectedSize = -1,
                            ExpectedMd5 = null,
                            RelativePath = item.DownloadFileName,
                            AllowResume = false,
                            UseDestinationAsPartial = true,
                        },
                        bytesDelta: null,
                        ct).ConfigureAwait(false);

                    // 对应 QtExtFileDownload::OnFinished（0x1402DDB60）：下载成功后把 .part 重命名为 *_dl_tmp。
                    if (!ops.TryMoveNoOverwrite(partPath, tempPath))
                        throw new IOException($"Could not rename '{partPath}' to '{tempPath}'.");

                    downloadedFiles++;
                    downloadedBytes += Math.Max(0, downloaded.Size);
                    itemSucceeded = true;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    CleanupSingleDownloadFiles(tempPath, partPath, ops);
                    stopped = true;
                    break;
                }
                catch (Exception ex) when (ex is FileDownloadException or IOException or UnauthorizedAccessException or HttpRequestException)
                {
                    // 对应 QtExtFileDownload 失败清理（sub_1402DE4D0）及 QtExtFileListDownload 重试（最多 3 次）。
                    CleanupSingleDownloadFiles(tempPath, partPath, ops);
                    downloadError = ex.Message;
                }
            }

            if (stopped || !itemSucceeded)
            {
                downloadSucceeded = false;
                break;
            }
        }

        // 对应 OnDownloadCofigFilesFinished（0x1403627E0）
        if (stopped || ct.IsCancellationRequested)
        {
            CleanupDownloadTmpFiles(items, ops);
            return StoppedResult(downloadedFiles, downloadedBytes, skipped);
        }

        if (!downloadSucceeded)
        {
            CleanupDownloadTmpFiles(items, ops);
            return new OfficialConfigCheckResult(
                Succeeded: false,
                Reason: OfficialConfigCheckReason.DownloadFailed,
                DownloadedFiles: downloadedFiles,
                DownloadedBytes: downloadedBytes,
                AppliedFiles: 0,
                SkippedFiles: skipped,
                RolledBackFiles: 0,
                Error: downloadError ?? "config file download failed");
        }

        // 阶段 3：_ApplyDownloadedFiles（0x140363E60）
        // 官方进入 _ApplyDownloadedFiles 后同步执行替换与回滚，不中途响应取消。
        var (appliedOk, appliedCount, rolledBackCount) = ApplyDownloadedFiles(items, ops, clock);
        if (!appliedOk)
        {
            // 对应 OnDownloadCofigFilesFinished（0x1403627E0:L159）：if (!applyOk) _CleanupDownloadTmpFiles()
            CleanupDownloadTmpFiles(items, ops);
            return new OfficialConfigCheckResult(
                Succeeded: false,
                Reason: OfficialConfigCheckReason.ApplyFailed,
                DownloadedFiles: downloadedFiles,
                DownloadedBytes: downloadedBytes,
                AppliedFiles: 0,
                SkippedFiles: skipped,
                RolledBackFiles: rolledBackCount,
                Error: $"Failed to apply downloaded official config files; rolled back {rolledBackCount} file(s).");
        }

        return new OfficialConfigCheckResult(
            Succeeded: true,
            Reason: OfficialConfigCheckReason.Success,
            DownloadedFiles: downloadedFiles,
            DownloadedBytes: downloadedBytes,
            AppliedFiles: appliedCount,
            SkippedFiles: skipped,
            RolledBackFiles: 0);
    }

    /// <summary>
    /// 对应 CGameConfigFilesChecker::_NeedDownloadConfigFile（0x140365DE0）：
    /// 仅检查目标路径非空、ServerMd5 非空、目标文件存在且其 MD5 与 ServerMd5 大小写不敏感匹配。
    /// </summary>
    private static async Task<(bool NeedDownload, bool Stopped)> NeedDownloadConfigFileAsync(
        string targetPath,
        string? serverMd5,
        IOfficialConfigFileOps ops,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(targetPath) ||
            string.IsNullOrEmpty(serverMd5) ||
            !ops.Exists(targetPath))
        {
            return (NeedDownload: true, Stopped: false);
        }

        try
        {
            var actualMd5 = await ops.ComputeMd5Async(targetPath, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return (NeedDownload: false, Stopped: true);

            var matched = !string.IsNullOrEmpty(actualMd5) &&
                          string.Equals(actualMd5, serverMd5, StringComparison.OrdinalIgnoreCase);
            return (NeedDownload: !matched, Stopped: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (NeedDownload: false, Stopped: true);
        }
    }

    /// <summary>
    /// 对应 CGameConfigFilesChecker::_PrepareDownloadFileName（0x140366270）：
    /// 从 baseName 开始依次试 index = 0..99（baseName / baseName_1 .. baseName_99）；
    /// 不存在或删除成功即选用，全部失败则保留原始 baseName（不触碰 .part）。
    /// </summary>
    private static string PrepareDownloadFileName(
        string saveDir,
        string baseDownloadFileName,
        IOfficialConfigFileOps ops)
    {
        if (string.IsNullOrEmpty(baseDownloadFileName) || string.IsNullOrEmpty(saveDir))
            return baseDownloadFileName;

        for (var index = 0; index < MaxTempCollisionAttempts; index++)
        {
            var candidateName = index == 0
                ? baseDownloadFileName
                : FormattableString.Invariant($"{baseDownloadFileName}_{index}");
            var fullPath = BuildDownloadFilePath(saveDir, candidateName);

            if (!ops.Exists(fullPath))
                return candidateName;

            if (ops.Delete(fullPath) && !ops.Exists(fullPath))
                return candidateName;
        }

        return baseDownloadFileName;
    }

    /// <summary>
    /// 对应 CGameConfigFilesChecker::_ApplyDownloadedFiles（0x140363E60）。
    /// </summary>
    private static (bool Succeeded, int AppliedCount, int RolledBackCount) ApplyDownloadedFiles(
        List<CheckItemState> items,
        IOfficialConfigFileOps ops,
        Func<DateTime> clock)
    {
        var applied = new List<(string DestPath, string? BackupPath)>(items.Count);

        foreach (var item in items)
        {
            if (!item.NeedDownload) continue;

            var srcPath = BuildDownloadFilePath(item.SaveDirectory, item.DownloadFileName);
            if (RenameDownloadFile(srcPath, item.TargetPath, ops, clock, out var backupPath))
            {
                applied.Add((item.TargetPath, backupPath));
                continue;
            }

            // 失败后严格逆序回滚之前已成功应用的所有项（0x140363E60:L223-L573）。
            for (var i = applied.Count - 1; i >= 0; i--)
            {
                var (dest, bak) = applied[i];
                var destCleared = ops.Delete(dest) || !ops.Exists(dest);
                if (!destCleared)
                {
                    var asidePath = MoveAside(dest, ops, clock);
                    destCleared = asidePath is not null;
                }

                if (string.IsNullOrEmpty(bak)) continue;

                if (destCleared)
                {
                    // 目标已腾空，将备份移回原路径（失败只跳过，继续回滚其余项）。
                    _ = ops.TryMoveNoOverwrite(bak, dest);
                }
                // 目标仍被占用时跳过恢复并保留 bak 文件（rollback skip restore, dest still occupied）。
            }

            return (Succeeded: false, AppliedCount: 0, RolledBackCount: applied.Count);
        }

        // 整组全部替换成功后，顺序删除所有非空备份文件（0x140363E60:L632-L643）。
        foreach (var (_, bak) in applied)
        {
            if (!string.IsNullOrEmpty(bak))
                _ = ops.Delete(bak);
        }

        return (Succeeded: true, AppliedCount: applied.Count, RolledBackCount: 0);
    }

    /// <summary>
    /// 对应 CGameConfigFilesChecker::_RenameDownloadFile（0x1403668E0）：
    /// 1) 源/目标为空或源不存在返回 false；
    /// 2) 源与目标（不区分大小写）相同直接跳过返回 true；
    /// 3) 若目标已存在，按当前本地时间生成 &lt;dest&gt;_yyyy_MM_dd_HH_mm_ss_fff_bak 并 MoveFileW 备份，备份失败返回 false；
    /// 4) MoveFileW(src, dest)：成功则输出 bak 路径；失败且存在 bak 时直接尝试 MoveFileW(bak, dest) 恢复。
    /// </summary>
    private static bool RenameDownloadFile(
        string srcPath,
        string destPath,
        IOfficialConfigFileOps ops,
        Func<DateTime> clock,
        out string? backupPath)
    {
        backupPath = null;
        if (string.IsNullOrEmpty(srcPath) || string.IsNullOrEmpty(destPath))
            return false;

        if (!ops.Exists(srcPath))
            return false;

        if (string.Equals(srcPath, destPath, StringComparison.OrdinalIgnoreCase))
            return true;

        string? localBackup = null;
        if (ops.Exists(destPath))
        {
            var timestamp = FormatOfficialTimestamp(clock());
            localBackup = $"{destPath}_{timestamp}_bak";
            if (!ops.TryMoveNoOverwrite(destPath, localBackup))
                return false;
        }

        if (ops.TryMoveNoOverwrite(srcPath, destPath))
        {
            backupPath = localBackup;
            return true;
        }

        if (!string.IsNullOrEmpty(localBackup))
            _ = ops.TryMoveNoOverwrite(localBackup, destPath);

        return false;
    }

    /// <summary>
    /// 对应 CGameConfigFilesChecker::_MoveAside（0x140365AF0）：
    /// 取当前本地时间 yyyy_MM_dd_HH_mm_ss_fff，循环 0..99 尝试 &lt;dest&gt;_&lt;ts&gt;_aside[ _1.._99 ]。
    /// </summary>
    private static string? MoveAside(string targetPath, IOfficialConfigFileOps ops, Func<DateTime> clock)
    {
        if (string.IsNullOrEmpty(targetPath) || !ops.Exists(targetPath))
            return null;

        var timestamp = FormatOfficialTimestamp(clock());
        var basePath = $"{targetPath}_{timestamp}_aside";

        for (var index = 0; index < MaxAsideCollisionAttempts; index++)
        {
            var candidate = index == 0
                ? basePath
                : FormattableString.Invariant($"{basePath}_{index}");
            if (ops.Exists(candidate)) continue;
            if (ops.TryMoveNoOverwrite(targetPath, candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// 对应 CGameConfigFilesChecker::_CleanupDownloadTmpFiles（0x140364A30）：
    /// 对全部 bNeedDownload 项，若 tmpPath 非空且不等于 destPath（忽略大小写），依次删除 tmpPath 与 tmpPath.part。
    /// </summary>
    private static void CleanupDownloadTmpFiles(List<CheckItemState> items, IOfficialConfigFileOps ops)
    {
        foreach (var item in items)
        {
            if (!item.NeedDownload) continue;

            var tmpPath = BuildDownloadFilePath(item.SaveDirectory, item.DownloadFileName);
            if (string.IsNullOrEmpty(tmpPath) ||
                string.Equals(tmpPath, item.TargetPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ops.Exists(tmpPath))
                _ = ops.Delete(tmpPath);

            var partPath = tmpPath + ".part";
            if (ops.Exists(partPath))
                _ = ops.Delete(partPath);
        }
    }

    /// <summary>
    /// 对应 QtExtFileDownload 清理逻辑（sub_1402DE4D0）：
    /// 尝试删除目标暂存文件及其 .part；若仍存在且删除失败，则依次尝试重命名为 .0、.1... 腾出路径。
    /// </summary>
    private static void CleanupSingleDownloadFiles(string tempPath, string partPath, IOfficialConfigFileOps ops)
    {
        foreach (var path in new[] { tempPath, partPath })
        {
            if (string.IsNullOrEmpty(path) || !ops.Exists(path)) continue;
            if (ops.Delete(path) && !ops.Exists(path)) continue;

            for (var i = 0; i < MaxPartCleanupRenameAttempts; i++)
            {
                var renamed = FormattableString.Invariant($"{path}.{i}");
                if (ops.TryMoveNoOverwrite(path, renamed)) break;
            }
        }
    }

    private static string BuildDownloadFilePath(string saveDirectory, string downloadFileName) =>
        string.IsNullOrEmpty(saveDirectory) || string.IsNullOrEmpty(downloadFileName)
            ? ""
            : LongPath.Full(Path.Combine(saveDirectory, downloadFileName));

    private static string NormalizeTargetPath(string targetPath)
    {
        var full = LongPath.Full(targetPath);
        if (DurableFile.Exists(full) && !OfficialStaging.IsPlain(full, 0))
            throw new InstallException($"Official config target '{full}' is not a plain file.");
        return full;
    }

    // Qt 的 "yyyy_MM_dd_hh_mm_ss_zzz" 在无 AP/ap 标记时为 24 小时制（00-23），对应 .NET 的 "HH"。
    private static string FormatOfficialTimestamp(DateTime localTime) =>
        localTime.ToString("yyyy_MM_dd_HH_mm_ss_fff", CultureInfo.InvariantCulture);

    private static OfficialConfigCheckResult StoppedResult(int downloadedFiles, long downloadedBytes, int skipped) =>
        new(
            Succeeded: false,
            Reason: OfficialConfigCheckReason.Stopped,
            DownloadedFiles: downloadedFiles,
            DownloadedBytes: downloadedBytes,
            AppliedFiles: 0,
            SkippedFiles: skipped,
            RolledBackFiles: 0,
            Error: "config file check stopped");

    private sealed record CheckItemState(
        OfficialConfigFileSpec Spec,
        string TargetPath,
        string SaveDirectory,
        string DownloadFileName,
        bool NeedDownload);

    private sealed class OsFileOps : IOfficialConfigFileOps
    {
        public bool Exists(string path) => DurableFile.Exists(path);

        public bool TryMoveNoOverwrite(string source, string destination)
        {
            try
            {
                // 对应 sub_14007B1A0（MoveFileW 不覆盖已存在目标，长路径自动带 \\?\ 前缀）。
                File.Move(LongPath.Io(source), LongPath.Io(destination), overwrite: false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public bool Delete(string path) =>
            !string.IsNullOrEmpty(path) && (!DurableFile.Exists(path) || DurableFile.TryDelete(path));

        public Task<string?> ComputeMd5Async(string path, CancellationToken ct) =>
            DurableFile.TryComputeMd5Async(path, null, ct);
    }
}
