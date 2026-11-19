using System.Runtime.InteropServices;

namespace HyperSDK.Platform.Interop;

internal static partial class Advapi32
{

    internal static readonly nint HkeyClassesRoot = unchecked((nint)(int)0x8000_0000u);
    internal static readonly nint HkeyCurrentUser = unchecked((nint)(int)0x8000_0001u);
    internal static readonly nint HkeyLocalMachine = unchecked((nint)(int)0x8000_0002u);

    internal const uint KeyQueryValue = 0x0001;
    internal const uint KeyEnumerateSubKeys = 0x0008;
    internal const uint KeyNotify = 0x0010;
    internal const uint StandardRightsRead = 0x0002_0000;
    internal const uint KeyWow6464Key = 0x0100;
    internal const uint KeyRead = StandardRightsRead | KeyQueryValue | KeyEnumerateSubKeys | KeyNotify;

    internal const uint RegSz = 1;
    internal const uint RegExpandSz = 2;
    internal const uint RegBinary = 3;
    internal const uint RegDword = 4;
    internal const uint RegMultiSz = 7;
    internal const uint RegQword = 11;

    internal const int ErrorSuccess = 0;
    internal const int ErrorFileNotFound = 2;
    internal const int ErrorMoreData = 234;
    internal const int ErrorNoMoreItems = 259;

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int RegOpenKeyEx(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial int RegQueryValueEx(
        nint hKey, string lpValueName, nint lpReserved, uint* lpType, byte* lpData, uint* lpcbData);

    [LibraryImport("advapi32.dll", EntryPoint = "RegEnumKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial int RegEnumKeyEx(
        nint hKey, uint dwIndex, char* lpName, uint* lpcchName, uint* lpReserved,
        char* lpClass, uint* lpcchClass, long* lpftLastWriteTime);

    [LibraryImport("advapi32.dll", EntryPoint = "RegCloseKey")]
    internal static partial int RegCloseKey(nint hKey);
}

internal sealed class RegKey : IDisposable
{
    private nint _handle;

    private RegKey(nint handle) => _handle = handle;

    public static RegKey? Open(nint root, string subKey)
    {
        var status = Advapi32.RegOpenKeyEx(root, subKey, 0, Advapi32.KeyRead | Advapi32.KeyWow6464Key, out var h);
        return status == Advapi32.ErrorSuccess ? new RegKey(h) : null;
    }

    public static RegKey? LocalMachine(string subKey) => Open(Advapi32.HkeyLocalMachine, subKey);

    public RegKey? OpenSubKey(string subKey) => _handle == 0 ? null : Open(_handle, subKey);

    public string? GetString(string name)
    {
        var raw = GetRaw(name, out var type);
        if (raw is null) return null;

        if (type is Advapi32.RegSz or Advapi32.RegExpandSz or Advapi32.RegMultiSz)
        {
            var chars = MemoryMarshal.Cast<byte, char>(raw);
            var end = chars.IndexOf('\0');
            if (end >= 0) chars = chars[..end];
            return chars.IsEmpty ? string.Empty : new string(chars);
        }

        if (type == Advapi32.RegBinary && raw.Length >= 2 && raw.Length % 2 == 0)
        {
            var chars = MemoryMarshal.Cast<byte, char>(raw);
            var end = chars.IndexOf('\0');
            if (end >= 0) chars = chars[..end];
            return chars.IsEmpty ? null : new string(chars);
        }

        return null;
    }

    public unsafe byte[]? GetRaw(string name, out uint type)
    {
        type = 0;
        if (_handle == 0) return null;

        uint size = 0;
        uint localType = 0;
        var status = Advapi32.RegQueryValueEx(_handle, name, 0, &localType, null, &size);
        if (status != Advapi32.ErrorSuccess && status != Advapi32.ErrorMoreData) return null;
        if (size == 0) { type = localType; return []; }
        if (size > 1024 * 1024) return null;

        var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            status = Advapi32.RegQueryValueEx(_handle, name, 0, &localType, p, &size);
        }
        if (status != Advapi32.ErrorSuccess) return null;

        type = localType;
        return size == buffer.Length ? buffer : buffer[..(int)size];
    }

    public byte[]? GetBinary(string name) => GetRaw(name, out _);

    public uint? GetUInt32(string name)
    {
        var raw = GetRaw(name, out _);
        return raw is { Length: >= 4 } ? BitConverter.ToUInt32(raw, 0) : null;
    }

    public ulong? GetUInt64(string name)
    {
        var raw = GetRaw(name, out _);
        return raw is { Length: >= 8 } ? BitConverter.ToUInt64(raw, 0) : null;
    }

    public unsafe List<string> GetSubKeyNames()
    {
        var names = new List<string>();
        if (_handle == 0) return names;

        const int max = 256;
        var buffer = stackalloc char[max];
        for (uint i = 0; ; i++)
        {
            uint len = max;
            var status = Advapi32.RegEnumKeyEx(_handle, i, buffer, &len, null, null, null, null);
            if (status == Advapi32.ErrorNoMoreItems) break;
            if (status != Advapi32.ErrorSuccess) break;
            names.Add(new string(buffer, 0, (int)len));
        }
        return names;
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h == 0) return;

        var status = Advapi32.RegCloseKey(h);
        if (status != Advapi32.ErrorSuccess)
            System.Diagnostics.Trace.WriteLine($"[registry] closing a key failed with Win32 error {status}.");
    }
}
