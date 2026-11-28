using HyperSDK.Abstractions;
using HyperSDK.Orchestration;

namespace HyperLauncher.Cli.Composition;

internal static class CliBootstrap
{
    public static BootstrapContext Create() => BootstrapContext.Create(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperLauncher"),
        GameChannel.Official);
}
