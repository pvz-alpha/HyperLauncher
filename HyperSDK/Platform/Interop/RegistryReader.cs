using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Registry;

namespace HyperSDK.Platform.Interop;

internal sealed class RegKey : IDisposable
{
    private nint _handle;

    private unsafe RegKey(HKEY handle) => _handle = (nint)handle.Value;

    public static unsafe RegKey? Open(HKEY root, string subKey)
    {
        fixed (char* p = subKey)
        {
            HKEY handle;
            var status = PInvoke.RegOpenKeyEx(root, p, 0,
                REG_SAM_FLAGS.KEY_READ | REG_SAM_FLAGS.KEY_WOW64_64KEY, &handle);
            return status == WIN32_ERROR.ERROR_SUCCESS ? new RegKey(handle) : null;
        }
    }

    public static RegKey? LocalMachine(string subKey) => Open(HKEY.HKEY_LOCAL_MACHINE, subKey);

    public RegKey? OpenSubKey(string subKey) => _handle == 0 ? null : Open((HKEY)_handle, subKey);

    public string? GetString(string name)
    {
        var raw = GetRaw(name, out var type);
        if (raw is null) return null;

        if (type is REG_VALUE_TYPE.REG_SZ or REG_VALUE_TYPE.REG_EXPAND_SZ or REG_VALUE_TYPE.REG_MULTI_SZ)
        {
            var chars = MemoryMarshal.Cast<byte, char>(raw);
            var end = chars.IndexOf('\0');
            if (end >= 0) chars = chars[..end];
            return chars.IsEmpty ? string.Empty : new string(chars);
        }

        if (type == REG_VALUE_TYPE.REG_BINARY && raw.Length >= 2 && raw.Length % 2 == 0)
        {
            var chars = MemoryMarshal.Cast<byte, char>(raw);
            var end = chars.IndexOf('\0');
            if (end >= 0) chars = chars[..end];
            return chars.IsEmpty ? null : new string(chars);
        }

        return null;
    }

    public unsafe byte[]? GetRaw(string name, out REG_VALUE_TYPE type)
    {
        type = 0;
        if (_handle == 0) return null;

        uint size = 0;
        var localType = default(REG_VALUE_TYPE);
        fixed (char* valueName = name)
        {
            var status = PInvoke.RegQueryValueEx((HKEY)_handle, valueName, null, &localType, null, &size);
            if (status is not (WIN32_ERROR.ERROR_SUCCESS or WIN32_ERROR.ERROR_MORE_DATA)) return null;
            if (size == 0) { type = localType; return []; }
            if (size > 1024 * 1024) return null;

            var buffer = new byte[size];
            fixed (byte* p = buffer)
            {
                status = PInvoke.RegQueryValueEx((HKEY)_handle, valueName, null, &localType, p, &size);
            }
            if (status != WIN32_ERROR.ERROR_SUCCESS) return null;
            type = localType;
            return size == buffer.Length ? buffer : buffer[..(int)size];
        }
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
            var status = PInvoke.RegEnumKeyEx((HKEY)_handle, i, buffer, &len, null, default, null, null);
            if (status != WIN32_ERROR.ERROR_SUCCESS) break;
            names.Add(new string(buffer, 0, (int)len));
        }
        return names;
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h == 0) return;

        var status = PInvoke.RegCloseKey((HKEY)h);
        if (status != WIN32_ERROR.ERROR_SUCCESS)
            System.Diagnostics.Trace.WriteLine($"[registry] closing a key failed with Win32 error {status}.");
    }
}
