namespace HyperSDK.Download;

public static class DiskSpacePreflight
{

    public static long? AvailableFreeSpace(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Ensure(string path, long requiredBytes, long marginBytes)
    {
        if (requiredBytes <= 0) return;

        var available = AvailableFreeSpace(path);
        if (available is not { } free) return;

        var needed = requiredBytes + marginBytes;
        if (free >= needed) return;

        var volume = Path.GetPathRoot(Path.GetFullPath(path)) ?? path;
        throw new InsufficientDiskSpaceException(volume, needed, free);
    }
}
