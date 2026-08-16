using System.Runtime.InteropServices;

namespace HyperSDK.Platform.Interop;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RtlOsVersionInfoExW
{
    public uint dwOSVersionInfoSize;
    public uint dwMajorVersion;
    public uint dwMinorVersion;
    public uint dwBuildNumber;
    public uint dwPlatformId;
    public fixed char szCSDVersion[128];
    public ushort wServicePackMajor;
    public ushort wServicePackMinor;
    public ushort wSuiteMask;
    public byte wProductType;
    public byte wReserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DisplayDeviceW
{
    public uint cb;
    public fixed char DeviceName[32];
    public fixed char DeviceString[128];
    public uint StateFlags;
    public fixed char DeviceID[128];
    public fixed char DeviceKey[128];
}

[StructLayout(LayoutKind.Sequential)]
internal struct SystemInfo
{
    public ushort wProcessorArchitecture;
    public ushort wReserved;
    public uint dwPageSize;
    public nint lpMinimumApplicationAddress;
    public nint lpMaximumApplicationAddress;
    public nuint dwActiveProcessorMask;
    public uint dwNumberOfProcessors;
    public uint dwProcessorType;
    public uint dwAllocationGranularity;
    public ushort wProcessorLevel;
    public ushort wProcessorRevision;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ShellExecuteInfoW
{
    public uint cbSize;
    public uint fMask;
    public nint hwnd;
    public char* lpVerb;
    public char* lpFile;
    public char* lpParameters;
    public char* lpDirectory;
    public int nShow;
    public nint hInstApp;
    public nint lpIDList;
    public char* lpClass;
    public nint hkeyClass;
    public uint dwHotKey;
    public nint hIconOrMonitor;
    public nint hProcess;
}

internal static partial class Ntdll
{

    [LibraryImport("ntdll.dll")]
    internal static unsafe partial int RtlGetVersion(RtlOsVersionInfoExW* lpVersionInformation);
}

internal static partial class User32
{
    internal const uint DisplayDeviceAttachedToDesktop = 0x0000_0001;
    internal const uint DisplayDeviceMirroringDriver = 0x0000_0008;

    internal const int SwHide = 0;
    internal const int SwShowNormal = 1;
    internal const int SwShowMinimized = 2;
    internal const int SwShowMaximized = 3;
    internal const int SwShowNoActivate = 4;
    internal const int SwRestore = 9;
    internal const int SwShowMinNoActive = 7;

    internal const uint AsfwAny = 0xFFFF_FFFF;

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool EnumDisplayDevices(
        string? lpDevice, uint iDevNum, DisplayDeviceW* lpDisplayDevice, uint dwFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllowSetForegroundWindow(uint dwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    internal static partial nint SetActiveWindow(nint hWnd);

    internal static readonly nint HwndTopmost = -1;
    internal static readonly nint HwndNoTopmost = -2;
    internal const uint SwpNoSize = 0x0001;
    internal const uint SwpNoMove = 0x0002;
    internal const uint SwpShowWindow = 0x0040;
}

internal static partial class Ole32
{
    internal const uint CoinitApartmentThreaded = 0x2;
    internal const uint CoinitMultiThreaded = 0x0;
    internal const uint CoinitDisableOle1Dde = 0x4;

    internal const uint ClsctxInprocServer = 0x1;

    internal const int SOk = 0;
    internal const int SFalse = 1;
    internal const int RpcEChangedMode = unchecked((int)0x8001_0106);

    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(
        in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    internal static partial void CoTaskMemFree(nint pv);
}

internal static partial class Shell32
{

    internal static readonly Guid FolderIdDesktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    internal static readonly Guid FolderIdPrograms = new("A77F5D77-2E2B-44C3-A6A2-ABA601054A51");
    internal static readonly Guid FolderIdPublicDesktop = new("C4AA340D-F20F-4863-AFEF-F87EF2E6BA25");
    internal static readonly Guid FolderIdCommonPrograms = new("0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8");

    internal const uint ShcneCreate = 0x0000_0002;
    internal const uint ShcneDelete = 0x0000_0004;
    internal const uint ShcneUpdateDir = 0x0000_1000;
    internal const uint ShcnfPathW = 0x0005;
    internal const uint ShcnfFlush = 0x1000;

    internal const uint SeeMaskNoCloseProcess = 0x0000_0040;
    internal const uint SeeMaskNoAsync = 0x0000_0100;
    internal const uint SeeMaskFlagNoUi = 0x0000_0400;
    internal const uint SeeMaskUnicode = 0x0000_4000;

    [LibraryImport("shell32.dll")]
    internal static partial int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);

    [LibraryImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    internal static unsafe partial void SHChangeNotify(uint wEventId, uint uFlags, void* dwItem1, void* dwItem2);

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool ShellExecuteEx(ShellExecuteInfoW* pExecInfo);

    internal static string? GetKnownFolder(in Guid folderId)
    {
        var hr = SHGetKnownFolderPath(in folderId, 0, 0, out var ptr);
        if (hr < 0 || ptr == 0) return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { Ole32.CoTaskMemFree(ptr); }
    }
}
