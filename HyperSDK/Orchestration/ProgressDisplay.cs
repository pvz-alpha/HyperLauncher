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

public static class ProgressDisplay
{

    public const string UnknownEta = "--:--:--";

    public static bool HidesSpeed(DownloadPhase phase) =>
        phase is DownloadPhase.Decompress or DownloadPhase.Copy;

    public static bool HidesEta(DownloadPhase phase) =>
        phase is DownloadPhase.Copy or DownloadPhase.Check or DownloadPhase.GameCompleteCheck;

    public static bool HidesAmount(DownloadPhase phase) => phase is DownloadPhase.Copy;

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
        var showAmount = !fakeData && !HidesAmount(phase);

        var speed = suppressRates ? 0 : Math.Max(0, progress.Speed ?? 0);

        TimeSpan? remaining = null;
        if (!suppressRates && progress.RemainingTime is { } seconds && seconds > 0 && !double.IsInfinity(seconds))
        {

            remaining = TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds));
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
                ? suppressRates ? "0 MB/S" : FormatSpeed(speed, culture)
                : "",
            EtaText = showEta ? FormatEta(suppressRates ? null : remaining, suppressRates) : "",
            AmountText = showAmount ? FormatAmount(progress.Value, progress.To, unit, culture) : "",
            IsActive = true,
        };
    }

    public static string FormatSpeed(double bytesPerSecond, CultureInfo? culture = null) =>
        ByteScale.Format(bytesPerSecond, culture) + "/S";

    public static string FormatEta(TimeSpan? remaining, bool unknown = false)
    {
        if (unknown) return UnknownEta;
        if (remaining is not { } value || value <= TimeSpan.Zero) return "00:00:00";

        var hours = (int)value.TotalHours;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{hours:00}:{value.Minutes:00}:{value.Seconds:00}");
    }

    public static string FormatAmount(long value, long total, ProgressUnit unit, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;

        return unit == ProgressUnit.Files
            ? value.ToString("N0", culture) + " / " + total.ToString("N0", culture)
            : ByteScale.Format(value, culture) + " / " + ByteScale.Format(total, culture);
    }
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
