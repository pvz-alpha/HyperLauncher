using Avalonia;
#if DEBUG
using Avalonia.Controls;
#endif
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Platform;

namespace HyperLauncher;

internal sealed class Program
{

    internal static SingleInstanceGuard? Guard { get; private set; }

    internal static BootstrapContext Bootstrap => _bootstrap ??= LauncherBootstrap.Create();
    private static BootstrapContext? _bootstrap;

    internal static LauncherArguments Activation { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        Activation = LauncherArguments.Parse(args);
        if (Activation.RegisterLinks) return WindowsLauncherLinks.Register() ? 0 : 1;

        var guard = new SingleInstanceGuard(Bootstrap);
        if (!guard.IsPrimary)
        {
            // 只向已运行窗口转交经过校验的游戏标识。
            guard.SignalPrimaryAsync(Activation.AppCode ?? "activate").GetAwaiter().GetResult();
            guard.Dispose();
            return 0;
        }

        Guard = guard;

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
        }
        finally
        {
            guard.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools(_ => { })
#endif
            .WithInterFont()
            .LogToTrace()
            .UseReactiveUI(_ => { });
}
