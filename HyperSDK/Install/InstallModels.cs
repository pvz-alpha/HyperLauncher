using HyperSDK.Models;

namespace HyperSDK.Install;

public enum ProgressUnit
{
    Bytes,
    Files,
}

public static class InstallPhases
{
    public static ProgressUnit UnitFor(DownloadPhase phase) => phase switch
    {
        DownloadPhase.Copy or DownloadPhase.GameCompleteCheck => ProgressUnit.Files,
        _ => ProgressUnit.Bytes,
    };

    public static IReadOnlyList<DownloadPhase> Pipeline { get; } =
    [
        DownloadPhase.Download,
        DownloadPhase.Check,
        DownloadPhase.Decompress,
        DownloadPhase.Copy,
    ];
}

public sealed record InstallProgress
{
    public InstallOperation Operation { get; init; }

    public DownloadPhase Phase { get; init; }

    public long Value { get; init; }

    public long Total { get; init; }

    public ProgressUnit Unit => InstallPhases.UnitFor(Phase);

    public string? CurrentFile { get; init; }

    public double? BytesPerSecond { get; init; }

    public double? SecondsRemaining { get; init; }

    public bool IsSynthetic { get; init; }

    public double Ratio => Total <= 0 ? 0 : Math.Clamp((double)Value / Total, 0, 1);

    public DownloadProgress ToDownloadProgress() => new()
    {
        From = 0,
        To = Total,
        Value = Value,
        Speed = BytesPerSecond,
        RemainingTime = SecondsRemaining,
    };

    public DownloadState ToDownloadState() => new()
    {
        Step = Phase,
        Progress = ToDownloadProgress(),
        FakeData = IsSynthetic ? true : null,
    };
}

public sealed record InstallerOptions
{

    public int DownloadConcurrency { get; init; } = 4;

    public int HashConcurrency { get; init; } = Math.Min(4, Environment.ProcessorCount);

    public bool TrustDownloaderHash { get; init; }

    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public bool EnforceDiskSpace { get; init; } = true;

    public ZipSlipPolicy ZipSlipPolicy { get; init; } = ZipSlipPolicy.Fail;
}

public sealed record PatchEntry
{

    public required string Path { get; init; }

    public required string PatchPath { get; init; }

    public string? BaseMd5 { get; init; }

    public long BaseSize { get; init; }

    public long PatchSize { get; init; }

    public int DiffType { get; init; } = 1;
}

public sealed record PackageEntry
{

    public required string Path { get; init; }

    // 完整安装包的 URL 来自 pkg.packs[]，它带有短期签名，不能再拼接到 files 前缀。
    public Uri? Url { get; init; }

    public string? Md5 { get; init; }

    public long Size { get; init; }

    public IReadOnlyList<string>? Contains { get; init; }
}

public sealed record InstallRequest
{
    public required string InstallRoot { get; init; }

    public required GameManifest Manifest { get; init; }

    public required string Version { get; init; }

    public string? AppCode { get; init; }

    public string? Branch { get; init; }

    public required Uri FileUrlPrefix { get; init; }

    public IReadOnlyList<PackageEntry>? Packages { get; init; }

    // pkg.total_size 表示官方整包安装的峰值占用；为零时回退到本地清单估算。
    public long TotalBytes { get; init; }

    public string? StagingRoot { get; init; }

    public bool AllowNonEmptyTarget { get; init; }
}

public sealed record UpdateRequest
{
    public required string InstallRoot { get; init; }

    public required GameManifest TargetManifest { get; init; }

    public required string TargetVersion { get; init; }

    public required Uri FileUrlPrefix { get; init; }

    public GameManifest? BaseManifest { get; init; }

    public Uri? PatchUrlPrefix { get; init; }

    public IReadOnlyList<PatchEntry>? Patches { get; init; }

    public IReadOnlyList<PackageEntry>? Packages { get; init; }

    public OfficialPatchPackage? OfficialPatch { get; init; }

    public string? PreDownloadStagingRoot { get; init; }

    public string? PreDownloadSourceVersion { get; init; }

    public string? PreDownloadTargetVersion { get; init; }

    public string? StagingRoot { get; init; }

    public bool RemoveObsoleteFiles { get; init; } = true;

    public string? Branch { get; init; }

    // 已完成确认和校验的更新可复用该计划，避免执行阶段再次扫描整套大清单。
    public UpdatePlan? PrecomputedPlan { get; init; }
}

public sealed record VerifyRequest
{
    public required string InstallRoot { get; init; }

    public required GameManifest Manifest { get; init; }

    public bool ReportUnexpectedFiles { get; init; }

    public bool SizeOnly { get; init; }
}

public sealed record RepairRequest
{
    public required string InstallRoot { get; init; }

    public required GameManifest Manifest { get; init; }

    public required Uri FileUrlPrefix { get; init; }

    public VerificationReport? Verification { get; init; }

    public string? StagingRoot { get; init; }

    public bool SizeOnly { get; init; }
}

public sealed record UninstallRequest
{
    public required string InstallRoot { get; init; }

    public GameManifest? Manifest { get; init; }

    public bool RemoveUserData { get; init; }

    public IReadOnlyList<string>? PreservePathPrefixes { get; init; }
}

public static class InstallDefaults
{

    public static IReadOnlyList<string> UserDataPrefixes { get; } =
    [
        "Persistent",
        "UserData",
        "SaveData",
        "Saves",
        "Screenshots",
        "Logs",
    ];
}

public enum MismatchKind
{

    Size,

    Hash,

    Unreadable,
}

public sealed record FileMismatch(ManifestFile Entry, MismatchKind Kind, long ActualSize, string? ActualMd5)
{
    public override string ToString() => Kind switch
    {
        MismatchKind.Size => $"{Entry.Path}: size {ActualSize}, expected {Entry.Size}",
        MismatchKind.Hash => $"{Entry.Path}: md5 {ActualMd5}, expected {Entry.Md5}",
        _ => $"{Entry.Path}: unreadable",
    };
}

public sealed record VerificationReport
{
    public IReadOnlyList<ManifestFile> Missing { get; init; } = [];

    public IReadOnlyList<FileMismatch> Mismatched { get; init; } = [];

    public IReadOnlyList<string> Unexpected { get; init; } = [];

    public int FilesChecked { get; init; }

    public long BytesChecked { get; init; }

    public TimeSpan Duration { get; init; }

    public bool IsComplete => Missing.Count == 0 && Mismatched.Count == 0;

    public IReadOnlyList<ManifestFile> Damaged =>
        [.. Missing.Concat(Mismatched.Select(m => m.Entry)).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
}

public enum FileAction
{

    Skip,

    Download,

    Patch,

    Remove,
}

public sealed record PlannedFile
{
    public required ManifestFile File { get; init; }
    public required FileAction Action { get; init; }
    public PatchEntry? Patch { get; init; }

    public required string Reason { get; init; }

    public long TransferSize => Action switch
    {
        FileAction.Download => File.Size,
        FileAction.Patch => Patch?.PatchSize ?? File.Size,
        _ => 0,
    };
}

public sealed record UpdatePlan
{
    public required IReadOnlyList<PlannedFile> Files { get; init; }

    public IEnumerable<PlannedFile> Transfers => Files.Where(f => f.Action is FileAction.Download or FileAction.Patch);

    public long BytesToTransfer => Transfers.Sum(f => f.TransferSize);

    public long StagingBytes => Files
        .Where(f => f.Action is FileAction.Download or FileAction.Patch)
        .Sum(f => f.Action == FileAction.Patch ? f.File.Size + (f.Patch?.PatchSize ?? 0) : f.File.Size);

    public int SkipCount => Files.Count(f => f.Action == FileAction.Skip);
    public int DownloadCount => Files.Count(f => f.Action == FileAction.Download);
    public int PatchCount => Files.Count(f => f.Action == FileAction.Patch);
    public int RemoveCount => Files.Count(f => f.Action == FileAction.Remove);

    public bool IsNoOp => DownloadCount == 0 && PatchCount == 0 && RemoveCount == 0;
}

public sealed record InstallResult
{
    public required InstallOperation Operation { get; init; }
    public required InstallStatus Status { get; init; }

    public string? Version { get; init; }

    public int FilesDownloaded { get; init; }
    public int FilesPatched { get; init; }
    public int FilesPlaced { get; init; }
    public int FilesRemoved { get; init; }
    public int FilesSkipped { get; init; }
    public int FilesExtracted { get; init; }
    public long BytesTransferred { get; init; }
    public TimeSpan Duration { get; init; }

    public VerificationReport? Verification { get; init; }

    public string? Error { get; init; }

    public bool Succeeded => Status == InstallStatus.Completed;
}

public sealed record UninstallResult
{
    public required InstallStatus Status { get; init; }
    public int FilesRemoved { get; init; }
    public int FilesPreserved { get; init; }
    public long BytesFreed { get; init; }
    public bool UserDataPreserved { get; init; }
    public string? Error { get; init; }
}

public enum InstallCondition
{

    NotInstalled,

    Installed,

    Busy,

    InterruptedInstall,

    InterruptedUpdate,

    InterruptedRepair,

    InterruptedUninstall,
}

public enum RecoveryAction
{
    None,

    Resume,

    RollBack,

    Discard,
}

public sealed record InstallInspection
{
    public required string InstallRoot { get; init; }
    public required InstallCondition Condition { get; init; }
    public required RecoveryAction Recommended { get; init; }
    public InstallStateDocument? State { get; init; }

    public string? Version => State?.Version;

    public bool RequiresRecovery => Condition is
        InstallCondition.InterruptedInstall or
        InstallCondition.InterruptedUpdate or
        InstallCondition.InterruptedRepair or
        InstallCondition.InterruptedUninstall;
}

public enum RecoveryDecision
{
    Automatic,
    Resume,
    RollBack,
    Discard,
}

public sealed record InstallRecoveryReport
{
    public required InstallCondition Was { get; init; }
    public required RecoveryAction Applied { get; init; }
    public int FilesRestored { get; init; }
    public int FilesDeleted { get; init; }
    public bool StagingPreserved { get; init; }
    public string? Version { get; init; }

    public bool IsConsistent { get; init; }
}

public class InstallException : Exception
{
    public InstallException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class InsufficientDiskSpaceException : InstallException
{
    public InsufficientDiskSpaceException(DiskSpacePlan plan)
        : base("Not enough free disk space: " + plan.Describe()) => Plan = plan;

    public DiskSpacePlan Plan { get; }
}

public sealed class InstallLockedException : InstallException
{
    public InstallLockedException(string installRoot)
        : base($"Another process is installing to '{installRoot}'.") => InstallRoot = installRoot;

    public string InstallRoot { get; }
}

public sealed class InstallRecoveryRequiredException : InstallException
{
    public InstallRecoveryRequiredException(InstallInspection inspection)
        : base($"'{inspection.InstallRoot}' was left in state {inspection.Condition}; " +
               $"run RecoverAsync ({inspection.Recommended}) before starting a new operation.")
        => Inspection = inspection;

    public InstallInspection Inspection { get; }
}
