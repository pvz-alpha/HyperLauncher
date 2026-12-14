using System.Runtime.InteropServices;
using HyperSDK.Abstractions;
using HyperSDK.Platform.Interop;
using Windows.Win32;

namespace HyperSDK.Platform;

/// <summary>
/// 管理进程与主窗口的 Windows AppUserModelID 及任务栏 Relaunch 属性。
/// 对应官方 1.7.3 CShellIconAssist（0x14009FD00 / 0x1400A06B0 / 0x1400A0BF0 / 0x1400A0C80 / 0x1400A0CC0）。
/// </summary>
public static class ShellWindowIdentity
{
    public const string IconRefreshAumidSuffix = ".IconRefresh";

    public static string BuildAppUserModelId(BootstrapContext bootstrap)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        var identity = !string.IsNullOrWhiteSpace(bootstrap.OfficialIdentityKey)
            ? bootstrap.OfficialIdentityKey.Trim().ToLowerInvariant()
            : "default";
        return $"hyperlauncher.launcher.{identity}";
    }

    public static bool TrySetProcessAppUserModelId(string appUserModelId)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(appUserModelId))
            return false;

        try
        {
            return PInvoke.SetCurrentProcessExplicitAppUserModelID(appUserModelId).Succeeded;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool TryApplyWindowProperties(
        nint hwnd,
        string appUserModelId,
        string launcherExecutablePath,
        string displayName,
        string? appIconPath = null)
    {
        if (!OperatingSystem.IsWindows() ||
            hwnd == 0 ||
            string.IsNullOrWhiteSpace(appUserModelId) ||
            string.IsNullOrWhiteSpace(launcherExecutablePath))
        {
            return false;
        }

        if (ShellLinkNative.TryGetWindowPropertyStore(hwnd, out var store) < 0 || store is null)
            return false;

        try
        {
            var exeFull = Path.GetFullPath(launcherExecutablePath);
            var effectiveIcon = !string.IsNullOrWhiteSpace(appIconPath) && File.Exists(appIconPath)
                ? Path.GetFullPath(appIconPath)
                : exeFull;

            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelId, appUserModelId);
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelRelaunchCommand, $"\"{exeFull}\"");
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelRelaunchDisplayNameResource,
                string.IsNullOrWhiteSpace(displayName) ? "HyperLauncher" : displayName);
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelRelaunchIconResource,
                $"{effectiveIcon},0");
            store.Commit();
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            ShellLinkNative.Release(store);
        }
    }

    public static bool TryClearWindowProperties(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
            return false;

        if (ShellLinkNative.TryGetWindowPropertyStore(hwnd, out var store) < 0 || store is null)
            return false;

        try
        {
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelId, null);
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelRelaunchCommand, null);
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelRelaunchDisplayNameResource, null);
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelRelaunchIconResource, null);
            store.Commit();
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            ShellLinkNative.Release(store);
        }
    }

    public static bool TrySetWindowAppUserModelId(nint hwnd, string appUserModelId, bool verifyReadBack = true)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0 || string.IsNullOrWhiteSpace(appUserModelId))
            return false;

        if (ShellLinkNative.TryGetWindowPropertyStore(hwnd, out var store) < 0 || store is null)
            return false;

        try
        {
            ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelId, appUserModelId);
            store.Commit();

            if (!verifyReadBack)
                return true;

            var actual = ShellLinkNative.ReadStringProperty(store, ShellLinkNative.PkeyAppUserModelId);
            return string.Equals(actual, appUserModelId, StringComparison.OrdinalIgnoreCase);
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            ShellLinkNative.Release(store);
        }
    }

    /// <summary>
    /// 对应官方 0x1400A0BF0：临时将窗口 AUMID 切至 &lt;aumid&gt;.IconRefresh 脱离任务栏分组；
    /// 若校验失败则立即回滚为原 AUMID。
    /// </summary>
    public static bool TryDetachTaskbarGroup(nint hwnd, string baseAppUserModelId)
    {
        if (string.IsNullOrWhiteSpace(baseAppUserModelId)) return false;

        var detached = baseAppUserModelId + IconRefreshAumidSuffix;
        if (TrySetWindowAppUserModelId(hwnd, detached, verifyReadBack: true))
            return true;

        TrySetWindowAppUserModelId(hwnd, baseAppUserModelId, verifyReadBack: false);
        return false;
    }

    /// <summary>
    /// 对应官方 0x1401C64B0 / 0x1400A0C80：恢复主窗口原 AUMID，失败时重试一次并做回读校验。
    /// </summary>
    public static bool TryRestoreTaskbarGroup(nint hwnd, string baseAppUserModelId)
    {
        if (string.IsNullOrWhiteSpace(baseAppUserModelId)) return false;
        return TrySetWindowAppUserModelId(hwnd, baseAppUserModelId, verifyReadBack: true) ||
               TrySetWindowAppUserModelId(hwnd, baseAppUserModelId, verifyReadBack: true);
    }
}
