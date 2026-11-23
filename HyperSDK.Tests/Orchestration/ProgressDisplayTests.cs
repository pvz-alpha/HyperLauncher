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
        var display = ProgressDisplay.Resolve(Downloading);

        Assert.Equal(25, display.Percent);
        // 官方 parseFloat(toFixed(1)) 会去掉整数后的 ".0"。
        Assert.Equal("10 MB / 40 MB", display.AmountText);
        Assert.Equal("18 MB/S", display.SpeedText);
        Assert.Equal("00:01:33", display.EtaText);
    }
}
