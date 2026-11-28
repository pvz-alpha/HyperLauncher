using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Install;

namespace HyperLauncher.Cli.Execution;

internal sealed class CliProgressRenderer(CliOutput output) : IProgress<DownloadState>
{
    private readonly Lock _gate = new();
    private (DownloadPhase Step, int Percent)? _last;

    public void Report(DownloadState value)
    {
        var p = value.Progress;
        if (p is null) return;
        var percent = p.To > p.From ? (int)Math.Clamp((p.Value - p.From) * 100d / (p.To - p.From), 0, 100) : 0;
        var key = (value.Step, percent);
        // 在同一锁内完成去重判断与输出，避免工作线程回调交错导致阶段切换丢失或乱序写出。
        lock (_gate)
        {
            if (_last == key) return;
            _last = key;
            output.Progress($"{value.Step}: {percent}% ({ProgressDisplay.FormatAmount(p.Value, p.To, InstallPhases.UnitFor(value.Step))})");
        }
    }
}
