using Avalonia.Media;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Dialogs;

/// <summary>
/// 更新确认框正文，对照官方 1.6.0 <c>CUpdateGameMsgBox</c>（sub_1401AE650）：
/// 所需空间后追加“（包含补丁：X）”，剩余空间不足时追加“（磁盘空间不足…）”，下方为 “- ” 开头的说明列表。
/// 官方机械硬盘完整补丁提醒尚未确认下载行为，暂不显示。
/// </summary>
public sealed record UpdateConfirmDetail
{
    public required string RequiredLabel { get; init; }

    public required string RequiredText { get; init; }

    public required string AvailableLabel { get; init; }

    public required string AvailableText { get; init; }

    public bool IsSufficient { get; init; } = true;

    public bool ShowUsage { get; init; }

    /// <summary>所需空间占剩余空间的比例，用于官方两色占用条。</summary>
    public double UsageRatio { get; init; }

    public IBrush AccentBrush { get; init; } = Brushes.White;

    public IReadOnlyList<string> Notes { get; init; } = [];

    public static UpdateConfirmDetail From(UpdateEstimate estimate, ILocalizationService loc, IBrush accent)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentNullException.ThrowIfNull(loc);

        var required = ProgressDisplay.FormatBytes(estimate.RequiredBytes);
        if (estimate.PatchBytes > 0)
            required += loc.Format("update.confirm.contain_patch", ProgressDisplay.FormatBytes(estimate.PatchBytes));

        var available = estimate.IsAvailableKnown ? ProgressDisplay.FormatBytes(estimate.AvailableBytes) : "--";
        if (!estimate.IsSufficient)
            available += loc["update.confirm.space_insufficient"];

        var notes = new List<string>();
        if (!estimate.HasPatchInfo)
        {
            notes.Add(loc["update.confirm.play_while_downloading"]);
        }
        else if (estimate.PreDownloadedBytes > 0)
        {
            notes.Add(loc.Format(
                "update.confirm.patch_size_predownloaded",
                ProgressDisplay.FormatBytes(estimate.PatchBytes),
                ProgressDisplay.FormatBytes(estimate.PreDownloadedBytes)));
        }
        else
        {
            notes.Add(loc.Format("update.confirm.patch_size", ProgressDisplay.FormatBytes(estimate.PatchBytes)));
        }

        return new UpdateConfirmDetail
        {
            RequiredLabel = loc["update.confirm.required_space"],
            RequiredText = required,
            AvailableLabel = loc["update.confirm.available_space"],
            AvailableText = available,
            IsSufficient = estimate.IsSufficient,
            ShowUsage = estimate.IsAvailableKnown && estimate.AvailableBytes > 0,
            UsageRatio = estimate.IsAvailableKnown && estimate.AvailableBytes > 0
                ? Math.Clamp((double)estimate.RequiredBytes / estimate.AvailableBytes, 0, 1)
                : 0,
            AccentBrush = accent,
            Notes = notes,
        };
    }
}
