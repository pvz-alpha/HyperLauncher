using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Install;

namespace HyperLauncher.Cli.Execution;

internal sealed class CliProgressRenderer(CliOutput output) : IProgress<DownloadState>
{
    private int _last = -1;
    public void Report(DownloadState value)
    {
        var p = value.Progress;
        if (p is null) return;
        var percent = p.To > p.From ? (int)Math.Clamp((p.Value - p.From) * 100d / (p.To - p.From), 0, 100) : 0;
        if (percent == _last) return;
        _last = percent;
        output.Progress($"{value.Step}: {percent}% ({ProgressDisplay.FormatAmount(p.Value, p.To, InstallPhases.UnitFor(value.Step))})");
    }
}
