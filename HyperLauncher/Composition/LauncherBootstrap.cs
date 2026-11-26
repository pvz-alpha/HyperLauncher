using HyperSDK.Abstractions;
using HyperSDK.Orchestration;

namespace HyperLauncher.Composition;

public static class LauncherBootstrap
{
    public static BootstrapContext Create() => BootstrapContext.Create(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperLauncher"),
        GameChannel.Official,
        typeof(LauncherBootstrap).Assembly.GetName().Version?.ToString(3) ?? "1.0.0");
}
