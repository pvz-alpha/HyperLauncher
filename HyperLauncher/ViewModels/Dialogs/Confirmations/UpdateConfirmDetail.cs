using System.Globalization;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

/// <summary>
/// 更新确认框正文，对照官方 1.6.0 <c>CUpdateGameMsgBox</c>（sub_1401AE650）：
/// 包含所需空间、剩余空间和补丁信息。
/// </summary>
public sealed record UpdateConfirmDetail
{
    public required string RequiredLabel { get; init; }

    public required string RequiredText { get; init; }

    public required string AvailableLabel { get; init; }

    public required string AvailableText { get; init; }

    public required string InsufficientText { get; init; }

    public bool IsSufficient { get; init; } = true;

    public bool ShowUsage { get; init; }

    /// <summary>所需空间占当前可用空间的比例。</summary>
    public double UsageRatio { get; init; }

    public required string Note { get; init; }

    public string? DiskNote { get; init; }

    public bool ShowDiskNote => DiskNote is not null;

    public static UpdateConfirmDetail From(UpdateEstimate estimate, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentNullException.ThrowIfNull(loc);

        var patchSize = FormatSpace(estimate.PatchBytes);
        // 预检不足时显示实际门槛，避免已显示空间足够却无法确认。
        var requiredBytes = estimate.IsSufficient ? estimate.PayloadBytes ?? estimate.RequiredBytes : estimate.RequiredBytes;
        var required = FormatSpace(requiredBytes);
        if (estimate.PatchBytes > 0)
            required += loc.Format("update.confirm.contain_patch", patchSize);

        var note = estimate switch
        {
            { HasPatchInfo: false } => loc["update.confirm.play_while_downloading"],
            { PreDownloadedBytes: > 0 } => loc.Format("update.confirm.patch_size_predownloaded",
                patchSize, FormatSpace(estimate.PreDownloadedBytes)),
            _ => loc.Format("update.confirm.patch_size", patchSize),
        };

        return new UpdateConfirmDetail
        {
            RequiredLabel = loc["update.confirm.required_space"],
            RequiredText = required,
            AvailableLabel = loc["update.confirm.available_space"],
            AvailableText = estimate.IsAvailableKnown ? FormatSpace(estimate.AvailableBytes) : "--",
            InsufficientText = loc["update.confirm.space_insufficient"],
            IsSufficient = estimate.IsSufficient,
            ShowUsage = estimate.IsAvailableKnown,
            UsageRatio = estimate.AvailableBytes > 0
                ? Math.Clamp((double)requiredBytes / estimate.AvailableBytes, 0, 1)
                : estimate.IsSufficient ? 0 : 1,
            Note = note,
            DiskNote = estimate is { IsMechanicalDisk: true, HasPatchInfo: true, PatchBytes: > 0 } &&
                       KnownGames.ByAppCode(estimate.AppCode)?.ProductName == "Endfield"
                ? loc.Format("update.confirm.mechanical_disk", patchSize)
                : null,
        };
    }

    // 更新确认使用原生空间单位，下载浮窗仍使用 Web 的下载量格式。
    private static string FormatSpace(long bytes) => bytes switch
    {
        >= 1L << 40 => FormatFractionalSpace(bytes, 1L << 40, "T"),
        >= 1L << 30 when (bytes & ((1L << 30) - 1)) != 0 =>
            FormatFractionalSpace(bytes, 1L << 30, "G"),
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes >> 30} G"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes >> 20} M"),
        >= 1L << 10 => string.Create(CultureInfo.InvariantCulture, $"{bytes >> 10} K"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, bytes)} Byte"),
    };

    private static string FormatFractionalSpace(long bytes, long unit, string suffix)
    {
        var hundredths = bytes % unit * 100 / unit;
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / unit}.{hundredths:00} {suffix}");
    }
}
