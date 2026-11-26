namespace HyperSDK.Models;

/// <summary>
/// 更新确认框所需的估算，对应官方 1.6.0 <c>CUpdateGameMsgBox</c> 的输入：所需空间（含补丁）、剩余空间、
/// 补丁大小及其中已预下载的部分。估算只用于展示，实际下载仍由安装器按 MD5 重新判定。
/// </summary>
public sealed record UpdateEstimate
{
    public required string AppCode { get; init; }

    public string? TargetVersion { get; init; }

    /// <summary>有官方补丁信息时显示“补丁 X”，否则显示“下载过程中，依旧可以正常游戏”。</summary>
    public bool HasPatchInfo { get; init; }

    /// <summary>安装卷具有可确认的机械寻道开销。</summary>
    public bool IsMechanicalDisk { get; init; }

    /// <summary>本次更新的补丁总大小；普通清单更新时为需要下载的文件总量。</summary>
    public long PatchBytes { get; init; }

    /// <summary>已完整命中的预下载缓存大小；未命中或不完整时为 0（安装器不会复用不完整的分卷）。</summary>
    public long PreDownloadedBytes { get; init; }

    /// <summary>安装器预检使用的所需空间（含下载、解压和安全余量）。</summary>
    public long RequiredBytes { get; init; }

    /// <summary>官方补丁预计占用的空间，未计入安装器的安全余量。</summary>
    public long? PayloadBytes { get; init; }

    /// <summary>目标卷可用空间；无法查询时为 -1。</summary>
    public long AvailableBytes { get; init; } = -1;

    public bool IsAvailableKnown => AvailableBytes >= 0;

    public bool IsSufficient => !IsAvailableKnown || AvailableBytes >= RequiredBytes;
}
