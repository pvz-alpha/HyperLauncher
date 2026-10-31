using System.Globalization;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public sealed record DownloadDisplay
{

    public static DownloadDisplay Idle { get; } = new();

    public DownloadPhase Phase { get; init; } = DownloadPhase.Download;

    public ProgressUnit Unit { get; init; } = ProgressUnit.Bytes;

    public long Value { get; init; }

    public long Total { get; init; }

    public double Ratio { get; init; }

    public int Percent { get; init; }

    public bool IsIndeterminate { get; init; }

    public bool ShowSpeed { get; init; }

    public bool ShowEta { get; init; }

    public bool ShowAmount { get; init; }

    public double SpeedBytesPerSecond { get; init; }

    public TimeSpan? Remaining { get; init; }

    public string SpeedText { get; init; } = "";

    public string EtaText { get; init; } = "";

    public string AmountText { get; init; } = "";

    public bool IsActive { get; init; }
}

/// <summary>
/// 下载进度展示规则，逐项对照官方 Web 0.2.15 的进度组件：百分比向下取整，字节按 1024 进位并保留至多 1 位小数，
/// 复制/完整性检查按文件数计数，各阶段分别隐藏速度、剩余时间或已处理量。
/// </summary>
public static class ProgressDisplay
{

    public const string UnknownEta = "--:--:--";

    // 官方暂停、排队和异常态固定显示 0 MB/S，而不是按单位阶梯格式化 0。
    public const string SuppressedSpeed = "0 MB/S";

    // 防止估算器在起步阶段给出天文数字时撑破布局；官方不设上限，但正常下载远低于此值。
    private const double MaxEtaHours = 9999;

    public static bool HidesSpeed(DownloadPhase phase) =>
        phase is DownloadPhase.Decompress or DownloadPhase.Copy;

    public static bool HidesEta(DownloadPhase phase) =>
        phase is DownloadPhase.Copy or DownloadPhase.Check or DownloadPhase.GameCompleteCheck;

    /// <summary>官方仅在解压阶段隐藏“已处理 / 总量”；复制阶段只在进度无效时隐藏。</summary>
    public static bool HidesAmount(DownloadPhase phase) => phase is DownloadPhase.Decompress;

    public static bool SuppressesRates(GameState state) =>
        state is GameState.Pause or GameState.Queue or GameState.Except;

    public static DownloadDisplay Resolve(
        DownloadState? state,
        GameState gameState = GameState.Download,
        CultureInfo? culture = null)
    {
        if (state?.Progress is not { } progress) return DownloadDisplay.Idle;

        culture ??= CultureInfo.CurrentCulture;

        var phase = state.Step;
        var unit = InstallPhases.UnitFor(phase);
        var fakeData = state.FakeData == true;
        var suppressRates = SuppressesRates(gameState);

        var span = progress.To - progress.From;
        var degenerate = span <= 0;
        var ratio = degenerate ? 0 : Math.Clamp((double)progress.Value / span, 0, 1);
        var percent = (int)Math.Floor(ratio * 100);

        var showSpeed = !HidesSpeed(phase);
        var showEta = !HidesEta(phase);
        // 复制阶段进度无效时官方显示 0% 且不显示数量，避免出现 "0 / 0"。
        var showAmount = !fakeData && !HidesAmount(phase) && !(degenerate && phase == DownloadPhase.Copy);

        var speed = suppressRates ? 0 : Math.Max(0, progress.Speed ?? 0);

        TimeSpan? remaining = null;
        if (!suppressRates && progress.RemainingTime is { } seconds && seconds > 0 && double.IsFinite(seconds))
        {
            remaining = TimeSpan.FromSeconds(Math.Floor(Math.Min(seconds, MaxEtaHours * 3600)));
        }

        return new DownloadDisplay
        {
            Phase = phase,
            Unit = unit,
            Value = progress.Value,
            Total = progress.To,
            Ratio = ratio,
            Percent = percent,
            IsIndeterminate = degenerate && phase == DownloadPhase.Copy,
            ShowSpeed = showSpeed,
            ShowEta = showEta,
            ShowAmount = showAmount,
            SpeedBytesPerSecond = speed,
            Remaining = remaining,
            SpeedText = showSpeed
                ? suppressRates ? SuppressedSpeed : FormatSpeed(speed)
                : "",
            EtaText = showEta ? FormatEta(suppressRates ? null : remaining, suppressRates) : "",
            AmountText = showAmount ? FormatAmount(progress.Value, progress.To, unit) : "",
            IsActive = true,
        };
    }

    /// <summary>
    /// 官方 <c>jg(value, 1)</c>：1024 进位、单位止于 GB、<c>parseFloat(toFixed(1))</c> 去掉多余的 0，
    /// 始终使用 “.” 小数点且不加千分位，因此与系统区域无关。
    /// </summary>
    public static string FormatBytes(double bytes)
    {
        if (double.IsNaN(bytes) || bytes <= 0) return "0 B";

        string[] units = ["B", "KB", "MB", "GB"];
        var index = 0;
        while (bytes >= 1024 && index < units.Length - 1)
        {
            bytes /= 1024;
            index++;
        }

        // toFixed 采用四舍五入（远离零），与 MidpointRounding.AwayFromZero 一致。
        var rounded = Math.Round(bytes, 1, MidpointRounding.AwayFromZero);
        return rounded.ToString("0.#", CultureInfo.InvariantCulture) + " " + units[index];
    }

    public static string FormatSpeed(double bytesPerSecond) => FormatBytes(bytesPerSecond) + "/S";

    public static string FormatEta(TimeSpan? remaining, bool unknown = false)
    {
        if (unknown) return UnknownEta;
        if (remaining is not { } value || value <= TimeSpan.Zero) return "00:00:00";

        var hours = (int)value.TotalHours;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{hours:00}:{value.Minutes:00}:{value.Seconds:00}");
    }

    /// <summary>
    /// 官方进度组件只在比值有效时更新显示数值，阶段切换间隙收到的 0/0 进度不会让百分比跳回 0。
    /// 与官方不同，这里只在同一阶段内保留旧值：换阶段后旧阶段的数值已无意义，宁可从 0 开始。
    /// </summary>
    public static DownloadState? HoldLastValid(DownloadState? previous, DownloadState? incoming)
    {
        if (incoming?.Progress is not { } progress) return incoming;
        if (progress.To - progress.From > 0) return incoming;
        if (previous?.Progress is not { } held || previous.Step != incoming.Step) return incoming;
        if (held.To - held.From <= 0) return incoming;

        return incoming with { Progress = held };
    }

    /// <summary>官方计数阶段直接输出整数，不加单位或千分位。</summary>
    public static string FormatAmount(long value, long total, ProgressUnit unit) =>
        unit == ProgressUnit.Files
            ? Math.Max(0, value).ToString(CultureInfo.InvariantCulture) + " / " +
              Math.Max(0, total).ToString(CultureInfo.InvariantCulture)
            : FormatBytes(value) + " / " + FormatBytes(total);
}

public static class ByteScale
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(double bytes, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;

        if (double.IsNaN(bytes) || bytes <= 0) return "0 B";

        var index = 0;
        var scaled = bytes;
        while (scaled >= 1024 && index < Units.Length - 1)
        {
            scaled /= 1024;
            index++;
        }

        return index == 0
            ? Math.Floor(scaled).ToString("N0", culture) + " B"
            : scaled.ToString("0.0", culture) + " " + Units[index];
    }
}
