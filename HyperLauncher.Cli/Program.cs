using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Parsing;
using HyperLauncher.Cli.Commands;

namespace HyperLauncher.Cli;

internal static class Program
{
    public static Task<int> Main(string[] args)
    {
        var root = RootCommandFactory.Create();
        return new CommandLineBuilder(root)
            .UseDefaults()
            .Build()
            .InvokeAsync(args);
    }
}
