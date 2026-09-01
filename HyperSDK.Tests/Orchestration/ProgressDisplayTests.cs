using System.Globalization;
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
        Assert.Equal("10.0 MB / 40.0 MB", display.AmountText);
        Assert.Equal("18.0 MB/S", display.SpeedText);
        Assert.Equal("00:01:33", display.EtaText);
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
