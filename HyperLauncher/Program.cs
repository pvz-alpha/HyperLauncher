using Avalonia;
#if DEBUG
using Avalonia.Controls;
#endif
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Platform;
using HyperSDK.Storage;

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
        var cleanArgs = ProcessElevation.StripAttemptMarker(args, out var elevationAttempted);
        Activation = LauncherArguments.Parse(cleanArgs);
        if (Activation.Setup != SetupAction.None)
        {
            try { return RunSetupActionAsync(Activation.Setup).GetAwaiter().GetResult() ? 0 : 1; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return 1;
            }
        }

        if (!ProcessElevation.IsElevated())
        {
            // 非管理员身份启动时通过 UAC 重新拉起管理员进程并立即退出当前进程；
            // 已尝试提权仍未获得管理员令牌时不再重试，避免无限弹窗。
            if (!elevationAttempted)
                _ = ProcessElevation.TryRelaunchElevated(cleanArgs);
            return 0;
        }

        var guard = new SingleInstanceGuard(Bootstrap);
        if (!guard.IsPrimary)
        {
            // 只向已运行窗口转交经过校验的游戏标识。
            guard.SignalPrimaryAsync(Activation.AppCode ?? "activate").GetAwaiter().GetResult();
            guard.Dispose();
            return 0;
        }

        Guard = guard;
        _ = ShellWindowIdentity.TrySetProcessAppUserModelId(ShellWindowIdentity.BuildAppUserModelId(Bootstrap));

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
        }
        finally
        {
            guard.Dispose();
        }
    }

    private static async Task<bool> RunSetupActionAsync(SetupAction action)
    {
        switch (action)
        {
            case SetupAction.RegisterLinks:
                return WindowsLauncherLinks.Register();
            case SetupAction.UnregisterLinks:
                var login = new WindowsRunAtLoginService();
                if (login.IsEnabled) login.SetEnabled(false);
                return WindowsLauncherLinks.Unregister();
            case SetupAction.EnableRunAtLogin:
                using (var guard = new SingleInstanceGuard(Bootstrap))
                {
                    if (!guard.IsPrimary) return false;
                    using var settings = new SettingsService(Bootstrap, importOfficialOnFirstRun: true);
                    await settings.LoadAsync();
                    var registration = new WindowsRunAtLoginService();
                    var wasEnabled = registration.IsEnabled;
                    registration.SetEnabled(true);
                    try
                    {
                        await settings.UpdateLauncherAsync(value => value with { RunAtLogin = true });
                        await settings.FlushAsync();
                    }
                    catch
                    {
                        if (!wasEnabled) registration.SetEnabled(false);
                        throw;
                    }
                    return true;
                }
            case SetupAction.RemoveManagedGames:
                using (var guard = new SingleInstanceGuard(Bootstrap))
                    return guard.IsPrimary && await ManagedGameCleanup.RemoveAsync(Bootstrap);
            default:
                return false;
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
