using System.Runtime.InteropServices;

namespace HyperSDK.Install;

internal static partial class VolumeNative
{
    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetDiskFreeSpaceEx(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetVolumePathName(string lpszFileName, char* lpszVolumePathName, uint cchBufferLength);
}

public sealed record VolumeRequirement(string Volume, long Required, long Available)
{
    public bool IsSufficient => Available < 0 || Available >= Required;

    public long Shortfall => IsSufficient ? 0 : Required - Available;
}

public sealed record DiskSpacePlan(IReadOnlyList<VolumeRequirement> Volumes)
{
    public bool IsSufficient => Volumes.All(v => v.IsSufficient);

    public string Describe() => string.Join("; ", Volumes.Select(v =>
        $"{v.Volume} needs {Format(v.Required)}, has {(v.Available < 0 ? "unknown" : Format(v.Available))}"));

    internal static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MiB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.##} KiB",
        _ => $"{bytes} B",
    };
}

public static class DiskSpace
{

    private const long FixedMargin = 64L * 1024 * 1024;

    public static long AvailableFor(string path)
    {
        var probe = NearestExistingDirectory(path);
        if (probe is null) return -1;

        if (OperatingSystem.IsWindows() &&
            VolumeNative.GetDiskFreeSpaceEx(probe, out var availableToCaller, out _, out _))
        {
            return (long)Math.Min(availableToCaller, (ulong)long.MaxValue);
        }

        try
        {
            var root = Path.GetPathRoot(probe);
            return root is null ? -1 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (ArgumentException) { return -1; }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }

    public static unsafe string VolumeOf(string path)
    {
        var probe = NearestExistingDirectory(path) ?? LongPath.Full(path);

        if (OperatingSystem.IsWindows())
        {
            const int max = 261;
            char* buffer = stackalloc char[max];
            if (VolumeNative.GetVolumePathName(probe, buffer, max))
                return new string(buffer);
        }

        return Path.GetPathRoot(probe) ?? probe;
    }

    public static bool SameVolume(string a, string b) =>
        string.Equals(VolumeOf(a), VolumeOf(b), StringComparison.OrdinalIgnoreCase);

    public static DiskSpacePlan Plan(string stagingRoot, string installRoot, long payloadBytes)
    {
        var margin = FixedMargin + payloadBytes / 100;
        var stagingVolume = VolumeOf(stagingRoot);
        var installVolume = VolumeOf(installRoot);

        if (string.Equals(stagingVolume, installVolume, StringComparison.OrdinalIgnoreCase))
        {
            return new DiskSpacePlan([
                new VolumeRequirement(stagingVolume, payloadBytes + margin, AvailableFor(stagingRoot)),
            ]);
        }

        return new DiskSpacePlan([
            new VolumeRequirement(stagingVolume, payloadBytes + margin, AvailableFor(stagingRoot)),
            new VolumeRequirement(installVolume, payloadBytes + margin, AvailableFor(installRoot)),
        ]);
    }

    private static string? NearestExistingDirectory(string path)
    {
        string current;
        try
        {
            current = LongPath.Full(path);
        }
        catch (ArgumentException)
        {
            return null;
        }

        for (var i = 0; i < 64; i++)
        {
            if (Directory.Exists(LongPath.Ext(current))) return current;
            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent.Length == current.Length) return null;
            current = parent;
        }

        return null;
    }
}
