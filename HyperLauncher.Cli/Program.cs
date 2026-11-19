using System.CommandLine;
using HyperLauncher.Cli.Commands;

namespace HyperLauncher.Cli;

internal static class Program
{
    public static Task<int> Main(string[] args)
    {
        var root = RootCommandFactory.Create();
        // Ctrl+C 由命令处理，给进行中的安装事务留出回滚时间。
        return root.Parse(args).InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null });
    }
}
