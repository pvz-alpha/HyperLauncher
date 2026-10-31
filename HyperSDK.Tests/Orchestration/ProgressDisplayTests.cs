using System.Globalization;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using Xunit;

namespace HyperSDK.Tests.Orchestration;

public sealed class ProgressDisplayTests
{
    private static readonly DownloadState Downloading = new()
    {
        Step = DownloadPhase.Download,
        Progress = new DownloadProgress
        {
            From = 0,
            To = 40L * 1024 * 1024,
            Value = 10L * 1024 * 1024,
            Speed = 18L * 1024 * 1024,
            RemainingTime = 93,
        },
    };

    [Fact]
    public void DownloadCardValuesMatchOfficialUnitsAndClockFormat()
    {
        var display = ProgressDisplay.Resolve(Downloading, culture: CultureInfo.InvariantCulture);

        Assert.Equal(25, display.Percent);
        // 官方 parseFloat(toFixed(1)) 会去掉整数后的 ".0"。
        Assert.Equal("10 MB / 40 MB", display.AmountText);
        Assert.Equal("18 MB/S", display.SpeedText);
        Assert.Equal("00:01:33", display.EtaText);
    }

    [Theory]
    [InlineData(0d, "0 B")]
    [InlineData(1023d, "1023 B")]
    [InlineData(1536d, "1.5 KB")]
    [InlineData(1024d * 1024 * 12.34, "12.3 MB")]
    [InlineData(1024d * 1024 * 12.96, "13 MB")]
    [InlineData(1024d * 1024 * 1024 * 3000, "3000 GB")]
    public void BytesUseOfficialLadderAndTrimTrailingZero(double bytes, string expected) =>
        Assert.Equal(expected, ProgressDisplay.FormatBytes(bytes));

    [Fact]
    public void ByteFormattingIgnoresCurrentCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("1.5 KB", ProgressDisplay.FormatBytes(1536));
            Assert.Equal("12345 / 67890", ProgressDisplay.FormatAmount(12345, 67890, ProgressUnit.Files));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void DecompressHidesAmountButCopyShowsFileCount()
    {
        var decompress = ProgressDisplay.Resolve(Downloading with { Step = DownloadPhase.Decompress });
        Assert.False(decompress.ShowAmount);
        Assert.False(decompress.ShowSpeed);
        Assert.True(decompress.ShowEta);

        var copy = ProgressDisplay.Resolve(new DownloadState
        {
            Step = DownloadPhase.Copy,
            Progress = new DownloadProgress { From = 0, To = 200, Value = 50 },
        });
        Assert.True(copy.ShowAmount);
        Assert.Equal("50 / 200", copy.AmountText);
        Assert.False(copy.ShowSpeed);
        Assert.False(copy.ShowEta);
    }

    [Fact]
    public void DegenerateCopyShowsZeroWithoutAmount()
    {
        var display = ProgressDisplay.Resolve(new DownloadState
        {
            Step = DownloadPhase.Copy,
            Progress = new DownloadProgress { From = 0, To = 0, Value = 0 },
        });

        Assert.Equal(0, display.Percent);
        Assert.False(display.ShowAmount);
    }

    [Fact]
    public void HoldLastValidKeepsSamePhaseProgressAcrossEmptyUpdates()
    {
        var empty = Downloading with { Progress = new DownloadProgress { From = 0, To = 0, Value = 0 } };

        var held = ProgressDisplay.HoldLastValid(Downloading, empty);
        Assert.Same(Downloading.Progress, held!.Progress);

        // 换阶段时不沿用上一阶段的数值。
        var nextPhase = empty with { Step = DownloadPhase.Decompress };
        Assert.Same(nextPhase, ProgressDisplay.HoldLastValid(Downloading, nextPhase));
    }

    [Theory]
    [InlineData(GameState.Pause)]
    [InlineData(GameState.Queue)]
    [InlineData(GameState.Except)]
    public void InactiveTransferStatesSuppressStaleRates(GameState state)
    {
        var display = ProgressDisplay.Resolve(Downloading, state, CultureInfo.InvariantCulture);

        Assert.Equal("0 MB/S", display.SpeedText);
        Assert.Equal(ProgressDisplay.UnknownEta, display.EtaText);
        Assert.Equal(25, display.Percent);
    }
}
