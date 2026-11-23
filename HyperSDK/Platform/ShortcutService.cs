using System.Runtime.InteropServices;
using HyperSDK.Abstractions;
using HyperSDK.Platform.Interop;
using Windows.Win32;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HyperSDK.Platform;

public sealed class ShortcutService(ITelemetry? telemetry = null) : IShortcutService
{
    private const string LinkExtension = ".lnk";

    private readonly ITelemetry? _telemetry = telemetry;

    public async Task<bool> CreateDesktopShortcutAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(targetPath)) return false;

            var linkPath = BuildLinkPath(UserDesktop, name);
            if (linkPath is null) return false;

            var target = Path.GetFullPath(targetPath);
            var workingDirectory = SafeDirectoryName(target);

            var created = await StaComThread
                .RunAsync(() => WriteAndVerify(linkPath, target, arguments, iconPath, workingDirectory, name), cancellationToken)
                .ConfigureAwait(false);

            if (created)
            {
                NotifyShell(linkPath);
                _telemetry?.Event(TelemetryEvents.AddDesktopShortcutClick, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["result"] = "ok",
                    ["path"] = linkPath,
                });
            }
            else
            {
                _telemetry?.Log(TelemetryLevel.Warning, $"Desktop shortcut '{name}' was not created.");
            }

            return created;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Error, "Desktop shortcut creation failed.", ex);
            return false;
        }
    }

    public bool DesktopShortcutExists(string name)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            foreach (var desktop in new[] { UserDesktop, CommonDesktop })
            {
                var path = BuildLinkPath(desktop, name);
                if (path is not null && File.Exists(path)) return true;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task<string?> ResolveDesktopShortcutAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            var linkPath = BuildLinkPath(UserDesktop, name);
            if (linkPath is null || !File.Exists(linkPath))
            {
                linkPath = BuildLinkPath(CommonDesktop, name);
                if (linkPath is null || !File.Exists(linkPath)) return null;
            }

            var path = linkPath;
            return await StaComThread.RunAsync(() => ReadTarget(path), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool DeleteDesktopShortcut(string name)
    {
        try
        {
            var linkPath = BuildLinkPath(UserDesktop, name);
            if (linkPath is null || !File.Exists(linkPath)) return false;

            File.Delete(linkPath);
            NotifyShell(linkPath, deleted: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool WriteAndVerify(
        string linkPath,
        string target,
        string? arguments,
        string? iconPath,
        string? workingDirectory,
        string description)
    {
        if (!Write(linkPath, target, arguments, iconPath, workingDirectory, description)) return false;

        var readBack = ReadShortcut(linkPath);
        return readBack is { } link
               && string.Equals(link.Target, target, StringComparison.OrdinalIgnoreCase)
               && string.Equals(link.Arguments, arguments ?? "", StringComparison.Ordinal);
    }

    private static bool Write(
        string linkPath,
        string target,
        string? arguments,
        string? iconPath,
        string? workingDirectory,
        string description)
    {
        var hr = ShellLinkNative.TryCreateShellLink(out var instance);
        if (hr < 0 || instance is null) return false;

        try
        {
            var link = (IShellLinkW)instance;

            link.SetPath(target);
            if (!string.IsNullOrEmpty(arguments)) link.SetArguments(arguments);
            if (!string.IsNullOrEmpty(workingDirectory)) link.SetWorkingDirectory(workingDirectory);

            var (icon, index) = SplitIconLocation(iconPath);
            if (icon is not null) link.SetIconLocation(icon, index);

            link.SetDescription(Clamp(description, ShellLinkNative.InfoTipSize - 1));
            link.SetShowCmd((int)SHOW_WINDOW_CMD.SW_SHOWNORMAL);

            var persist = (IPersistFile)instance;
            persist.Save(linkPath, 1);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        catch (InvalidCastException)
        {

            return false;
        }
        finally
        {
            ShellLinkNative.Release(instance);
        }
    }

    private static string? ReadTarget(string linkPath) => ReadShortcut(linkPath)?.Target;

    private static unsafe (string Target, string Arguments)? ReadShortcut(string linkPath)
    {
        var hr = ShellLinkNative.TryCreateShellLink(out var instance);
        if (hr < 0 || instance is null) return null;

        try
        {
            ((IPersistFile)instance).Load(linkPath, ShellLinkNative.StgmRead);

            var link = (IShellLinkW)instance;
            var buffer = stackalloc char[ShellLinkNative.MaxPath];
            var findData = stackalloc byte[ShellLinkNative.Win32FindDataSize];
            buffer[0] = '\0';

            link.GetPath(buffer, ShellLinkNative.MaxPath, findData, ShellLinkNative.SlgpRawPath);

            var target = new string(buffer);
            if (target.Length == 0) return null;

            const int maxArguments = 4096;
            var arguments = stackalloc char[maxArguments];
            arguments[0] = '\0';
            link.GetArguments(arguments, maxArguments);
            return (target, new string(arguments));
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidCastException)
        {
            return null;
        }
        finally
        {
            ShellLinkNative.Release(instance);
        }
    }

    private static unsafe void NotifyShell(string linkPath, bool deleted = false)
    {

        fixed (char* p = linkPath)
        {
            PInvoke.SHChangeNotify(
                deleted ? SHCNE_ID.SHCNE_DELETE : SHCNE_ID.SHCNE_CREATE,
                SHCNF_FLAGS.SHCNF_PATHW | SHCNF_FLAGS.SHCNF_FLUSH,
                p,
                null);
        }
    }

    private static string? UserDesktop =>
        GetKnownFolder(PInvoke.FOLDERID_Desktop)
        ?? NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

    private static string? CommonDesktop =>
        GetKnownFolder(PInvoke.FOLDERID_PublicDesktop)
        ?? NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

    private static unsafe string? GetKnownFolder(in Guid folderId)
    {
        var result = PInvoke.SHGetKnownFolderPath(in folderId, 0, default, out var path);
        try
        {
            return result.Value >= 0 && path.Value is not null ? path.ToString() : null;
        }
        finally
        {
            PInvoke.CoTaskMemFree(path.Value);
        }
    }

    private static string? BuildLinkPath(string? desktop, string name)
    {
        if (string.IsNullOrEmpty(desktop)) return null;

        var fileName = SanitiseFileName(name);
        return fileName.Length == 0 ? null : Path.Combine(desktop, fileName + LinkExtension);
    }

    private static string SanitiseFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = stackalloc char[Math.Min(name.Length, 120)];
        var written = 0;

        foreach (var c in name)
        {
            if (written == buffer.Length) break;
            if (char.IsControl(c) || invalid.Contains(c)) continue;
            buffer[written++] = c;
        }

        return new string(buffer[..written]).Trim().TrimEnd('.');
    }

    private static (string? Path, int Index) SplitIconLocation(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return (null, 0);

        var comma = iconPath.LastIndexOf(',');
        if (comma > 0 && int.TryParse(iconPath.AsSpan(comma + 1), out var index))
        {
            return (iconPath[..comma], index);
        }

        return (iconPath, 0);
    }

    private static string? SafeDirectoryName(string path)
    {
        try
        {
            return NullIfEmpty(Path.GetDirectoryName(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
