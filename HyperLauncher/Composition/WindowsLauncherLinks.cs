using System.Security;
using Microsoft.Win32;

namespace HyperLauncher.Composition;

internal static class WindowsLauncherLinks
{
    private const string Registration = @"Software\Classes\" + LauncherArguments.LinkScheme;
    private const string OwnerName = "HyperLauncherOwner";
    private const string Owner = "HyperLauncher";

    public static string? ExecutablePath
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "HyperLauncher.exe");
            return File.Exists(path) ? path : null;
        }
    }

    public static bool Register()
    {
        if (ExecutablePath is not { } executable || !OperatingSystem.IsWindows()) return false;

        try
        {
            using var existing = Registry.CurrentUser.OpenSubKey(Registration)
                ?? Registry.LocalMachine.OpenSubKey(Registration);
            if (existing is not null && !Equals(existing.GetValue(OwnerName), Owner)) return false;

            using var key = Registry.CurrentUser.CreateSubKey(Registration);
            key.SetValue(OwnerName, Owner);
            key.SetValue("", "URL:HyperLauncher");
            using var command = key.CreateSubKey(@"shell\open\command");
            var value = OpenCommand(executable);
            command.SetValue("", value);
            if (!Equals(command.GetValue(""), value)) return false;
            key.SetValue("URL Protocol", "");
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    public static bool Unregister()
    {
        if (ExecutablePath is not { } executable || !OperatingSystem.IsWindows()) return false;

        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Registration))
            {
                if (!Equals(key?.GetValue(OwnerName), Owner)) return true;
                using var command = key!.OpenSubKey(@"shell\open\command");
                if (!string.Equals(command?.GetValue("") as string, OpenCommand(executable), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            Registry.CurrentUser.DeleteSubKeyTree(Registration, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    private static string OpenCommand(string executable) => $"\"{executable}\" \"%1\"";
}
