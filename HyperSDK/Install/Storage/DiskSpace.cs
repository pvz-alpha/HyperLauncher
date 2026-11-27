using Windows.Win32;

namespace HyperSDK.Install;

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
            PInvoke.GetDiskFreeSpaceEx(probe, out var availableToCaller, out _, out _))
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

    public static string VolumeOf(string path)
    {
        var probe = NearestExistingDirectory(path) ?? LongPath.Full(path);

        if (OperatingSystem.IsWindows())
        {
            Span<char> buffer = stackalloc char[261];
            if (PInvoke.GetVolumePathName(probe, buffer) && buffer.IndexOf('\0') is >= 0 and var end)
                return new string(buffer[..end]);
        }

        return Path.GetPathRoot(probe) ?? probe;
    }

    public static bool SameVolume(string a, string b) =>
        string.Equals(VolumeOf(a), VolumeOf(b), StringComparison.OrdinalIgnoreCase);

    public static DiskSpacePlan Plan(string stagingRoot, string installRoot, long payloadBytes, bool includeMargin = true)
    {
        var required = includeMargin ? payloadBytes + FixedMargin + payloadBytes / 100 : payloadBytes;
        var stagingVolume = VolumeOf(stagingRoot);
        var installVolume = VolumeOf(installRoot);

        if (string.Equals(stagingVolume, installVolume, StringComparison.OrdinalIgnoreCase))
        {
            return new DiskSpacePlan([
                new VolumeRequirement(stagingVolume, required, AvailableFor(stagingRoot)),
            ]);
        }

        return new DiskSpacePlan([
            new VolumeRequirement(stagingVolume, required, AvailableFor(stagingRoot)),
            new VolumeRequirement(installVolume, required, AvailableFor(installRoot)),
        ]);
    }

    internal static string? NearestExistingDirectory(string path)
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
