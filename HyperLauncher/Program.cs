using Avalonia;
using FFmpegVideoPlayer.Core;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Platform;
using ReactiveUI.Avalonia.Reactive;

namespace HyperLauncher
{
    internal sealed class Program
    {

        internal static SingleInstanceGuard? Guard { get; private set; }

        internal static BootstrapContext Bootstrap { get; private set; } = LauncherBootstrap.Create();

        [STAThread]
        public static int Main(string[] args)
        {
            FFmpegInitializer.Initialize();
            Bootstrap = LauncherBootstrap.Create();

            var guard = new SingleInstanceGuard(Bootstrap);
            if (!guard.IsPrimary)
            {
                guard.SignalPrimaryAsync(Environment.CommandLine).GetAwaiter().GetResult();
                guard.Dispose();
                return 0;
            }

            Guard = guard;

            try
            {
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            finally
            {
                guard.Dispose();
            }

            return 0;
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                .UsePlatformDetect()
#if DEBUG
                .WithDeveloperTools()
#endif
                .WithInterFont()
                .LogToTrace()
                .UseReactiveUI(_ => { });
    }
}
