using System.Globalization;
using HyperSDK.Platform.Interop;
using Windows.Win32;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.SystemInformation;

namespace HyperSDK.Platform;

internal static class HardwareProbe
{
    internal const string CpuKeyPath = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
    internal const string BiosKeyPath = @"HARDWARE\DESCRIPTION\System\BIOS";
    internal const string CurrentVersionKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    internal const string DisplayClassKeyPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    internal static string? CpuName()
    {
        var brand = Safe(CpuId.BrandString);
        if (!string.IsNullOrWhiteSpace(brand)) return brand;

        using var key = RegKey.LocalMachine(CpuKeyPath);
        return Clean(key?.GetString("ProcessorNameString"));
    }

    internal static string? CpuNameFromRegistry()
    {
        using var key = RegKey.LocalMachine(CpuKeyPath);
        return Clean(key?.GetString("ProcessorNameString"));
    }

    internal static string? CpuVendorFromRegistry()
    {
        using var key = RegKey.LocalMachine(CpuKeyPath);
        return Clean(key?.GetString("VendorIdentifier"));
    }

    internal static uint? MicrocodeRevision() => ReadRevision("Update Revision");

    internal static uint? PreviousMicrocodeRevision() => ReadRevision("Previous Update Revision");

    private static uint? ReadRevision(string valueName)
    {
        using var key = RegKey.LocalMachine(CpuKeyPath);
        var raw = key?.GetBinary(valueName);
        if (raw is null) return null;

        if (raw.Length >= 8)
        {
            var high = BitConverter.ToUInt32(raw, 4);
            if (high != 0) return high;

            var low = BitConverter.ToUInt32(raw, 0);
            return low == 0 ? null : low;
        }

        if (raw.Length >= 4)
        {
            var value = BitConverter.ToUInt32(raw, 0);
            return value == 0 ? null : value;
        }

        return null;
    }

    internal static string FormatRevision(uint revision) =>
        "0x" + revision.ToString("X", CultureInfo.InvariantCulture);

    internal static string? BaseboardName()
    {
        using var key = RegKey.LocalMachine(BiosKeyPath);
        if (key is null) return null;

        var manufacturer = Clean(key.GetString("BaseBoardManufacturer"));
        var product = Clean(key.GetString("BaseBoardProduct"));

        if (manufacturer is null) return product;
        if (product is null) return manufacturer;

        return product.Contains(manufacturer, StringComparison.OrdinalIgnoreCase)
            ? product
            : manufacturer + " " + product;
    }

    internal static string? BiosVersion()
    {
        using var key = RegKey.LocalMachine(BiosKeyPath);
        return Clean(key?.GetString("BIOSVersion"));
    }

    internal static string? BiosReleaseDate()
    {
        using var key = RegKey.LocalMachine(BiosKeyPath);
        return Clean(key?.GetString("BIOSReleaseDate"));
    }

    internal static string? SystemModel()
    {
        using var key = RegKey.LocalMachine(BiosKeyPath);
        if (key is null) return null;

        var manufacturer = Clean(key.GetString("SystemManufacturer"));
        var product = Clean(key.GetString("SystemProductName"));

        if (manufacturer is null) return product;
        if (product is null) return manufacturer;

        return product.Contains(manufacturer, StringComparison.OrdinalIgnoreCase)
            ? product
            : manufacturer + " " + product;
    }

    internal static unsafe long TotalPhysicalMemory()
    {
        var status = default(MEMORYSTATUSEX);
        status.dwLength = (uint)sizeof(MEMORYSTATUSEX);

        if (!PInvoke.GlobalMemoryStatusEx(ref status)) return 0;

        return status.ullTotalPhys > long.MaxValue ? 0 : (long)status.ullTotalPhys;
    }

    internal static unsafe long AvailablePhysicalMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)sizeof(MEMORYSTATUSEX) };
        return PInvoke.GlobalMemoryStatusEx(ref status) && status.ullAvailPhys <= long.MaxValue
            ? (long)status.ullAvailPhys : 0;
    }

    internal static unsafe IReadOnlyList<string> GpuNames()
    {
        var names = new List<string>(2);

        for (uint index = 0; index < 16; index++)
        {
            var device = default(DISPLAY_DEVICEW);
            device.cb = (uint)sizeof(DISPLAY_DEVICEW);

            if (!PInvoke.EnumDisplayDevices(default, index, &device, 0)) break;
            if ((device.StateFlags & DISPLAY_DEVICE_STATE_FLAGS.DISPLAY_DEVICE_MIRRORING_DRIVER) != 0) continue;

            var name = device.DeviceString.ToString().Trim();
            if (name.Length == 0) continue;
            if (names.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;

            names.Add(name);
        }

        if (names.Count > 0) return names;

        using var root = RegKey.LocalMachine(DisplayClassKeyPath);
        if (root is null) return names;

        foreach (var subKeyName in root.GetSubKeyNames())
        {

            if (subKeyName.Length != 4 || !uint.TryParse(subKeyName, out _)) continue;

            using var instance = root.OpenSubKey(subKeyName);
            var description = Clean(instance?.GetString("DriverDesc"));
            if (description is null) continue;
            if (names.Contains(description, StringComparer.OrdinalIgnoreCase)) continue;

            names.Add(description);
        }

        return names;
    }

    internal static unsafe IReadOnlyList<GraphicsDriver> GraphicsDrivers()
    {
        const string machinePrefix = @"\Registry\Machine\";
        var results = new List<GraphicsDriver>(2);
        for (uint index = 0; ; index++)
        {
            var device = new DISPLAY_DEVICEW { cb = (uint)sizeof(DISPLAY_DEVICEW) };
            if (!PInvoke.EnumDisplayDevices(default, index, &device, 0)) break;
            var id = device.DeviceID.ToString();
            var path = device.DeviceKey.ToString();
            if (!id.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase) || id.Length < 12 ||
                !path.StartsWith(machinePrefix, StringComparison.OrdinalIgnoreCase)) continue;

            var vendorId = id.AsSpan(8, 4);
            GraphicsVendor? vendor = vendorId.Equals("10DE", StringComparison.OrdinalIgnoreCase)
                ? GraphicsVendor.Nvidia
                : vendorId switch
                {
                    "1002" => GraphicsVendor.Amd,
                    "8086" => GraphicsVendor.Intel,
                    _ => null,
                };
            if (vendor is null) continue;

            using var key = RegKey.LocalMachine(path[machinePrefix.Length..]);
            if (!Version.TryParse(key?.GetString("DriverVersion"), out var driver) || driver.Revision < 0) continue;
            var date = DateOnly.TryParseExact(key?.GetString("DriverDate"), "M-d-yyyy", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed) ? parsed : (DateOnly?)null;
            var adapter = new GraphicsDriver(vendor.Value, device.DeviceString.ToString(), id, driver, date);
            if (!results.Contains(adapter)) results.Add(adapter);
        }
        return results;
    }

    internal static unsafe string? OsVersion()
    {
        uint major = 0, minor = 0, build = 0;

        var info = default(OSVERSIONINFOW);
        info.dwOSVersionInfoSize = (uint)sizeof(OSVERSIONINFOW);
        if (Windows.Wdk.PInvoke.RtlGetVersion(&info).Value == 0)
        {
            major = info.dwMajorVersion;
            minor = info.dwMinorVersion;
            build = info.dwBuildNumber;
        }

        using var key = RegKey.LocalMachine(CurrentVersionKeyPath);
        var product = Clean(key?.GetString("ProductName"));
        var display = Clean(key?.GetString("DisplayVersion"));
        var updateBuild = key?.GetUInt32("UBR");

        if (build == 0)
        {
            var currentBuild = Clean(key?.GetString("CurrentBuildNumber"));
            if (currentBuild is not null && uint.TryParse(currentBuild, out var parsed)) build = parsed;
        }

        if (build == 0 && product is null) return null;

        if (product is not null && build >= 22000)
        {
            product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);
        }

        var version = build > 0
            ? updateBuild is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{build}.{updateBuild}")
                : string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{build}")
            : null;

        var architecture = NativeArchitecture();

        return string.Join(' ', new[]
        {
            product,
            display,
            version is null ? null : "(" + version + ")",
            architecture,
        }.Where(static part => !string.IsNullOrEmpty(part)));
    }

    internal static string? NativeArchitecture()
    {
        PInvoke.GetNativeSystemInfo(out var info);

        return info.Anonymous.Anonymous.wProcessorArchitecture switch
        {
            PROCESSOR_ARCHITECTURE.PROCESSOR_ARCHITECTURE_AMD64 => "x64",
            PROCESSOR_ARCHITECTURE.PROCESSOR_ARCHITECTURE_ARM64 => "arm64",
            PROCESSOR_ARCHITECTURE.PROCESSOR_ARCHITECTURE_INTEL => "x86",
            PROCESSOR_ARCHITECTURE.PROCESSOR_ARCHITECTURE_ARM => "arm",
            PROCESSOR_ARCHITECTURE.PROCESSOR_ARCHITECTURE_IA64 => "ia64",
            _ => null,
        };
    }

    private static string? Clean(string? value)
    {
        if (value is null) return null;

        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;

        return trimmed.StartsWith("To Be Filled", StringComparison.OrdinalIgnoreCase)
               || trimmed.Equals("Default string", StringComparison.OrdinalIgnoreCase)
               || trimmed.Equals("System Product Name", StringComparison.OrdinalIgnoreCase)
               || trimmed.Equals("System manufacturer", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
