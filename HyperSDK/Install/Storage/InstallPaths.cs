using System.Buffers;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;

namespace HyperSDK.Install;

public static class InstallPaths
{

    public const string LauncherTemporaryDirectoryName = "launcher_tmp";

    public const string PayloadDirectoryName = "payload";

    public const string PackagesDirectoryName = "packages";

    public const string PatchesDirectoryName = "patches";

    public const string InstalledManifestFileName = "game_files";

    internal static string TemporaryDirectory(string installRoot) =>
        Path.Combine(LongPath.Full(installRoot), LauncherTemporaryDirectoryName);

    internal static string RootKey(string installRoot) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(LongPath.Full(installRoot)).ToUpperInvariant())));

    public static string InstalledManifestFile(string installRoot) =>
        Path.Combine(LongPath.Full(installRoot), InstalledManifestFileName);

    public static string DefaultStagingRoot(string installRoot) =>
        Path.Combine(Path.GetTempPath(), "HyperLauncher", "transfer", RootKey(installRoot));

    public static string PayloadDirectory(string stagingRoot) =>
        Path.Combine(LongPath.Full(stagingRoot), PayloadDirectoryName);

    public static string PackagesDirectory(string stagingRoot) =>
        Path.Combine(LongPath.Full(stagingRoot), PackagesDirectoryName);

    public static string PatchesDirectory(string stagingRoot) =>
        Path.Combine(LongPath.Full(stagingRoot), PatchesDirectoryName);

    public static bool IsBookkeeping(string relativePath) =>
        relativePath.StartsWith(LauncherTemporaryDirectoryName + '/', StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals(LauncherTemporaryDirectoryName, StringComparison.OrdinalIgnoreCase);

    internal static void PruneTemporaryDirectory(string root) =>
        DurableFile.PruneEmptyDirectories(TemporaryDirectory(root), root);
}

public static class LongPath
{

    public const int PrefixThreshold = 240;

    private const string FilePrefix = @"\\?\";
    private const string UncPrefix = @"\\?\UNC\";

    public static string Full(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetFullPath(Strip(path));
    }

    public static string Ext(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return fullPath;
        if (fullPath.Length < PrefixThreshold) return fullPath;
        if (fullPath.StartsWith(FilePrefix, StringComparison.Ordinal)) return fullPath;
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return fullPath;

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? UncPrefix + fullPath[2..]
            : FilePrefix + fullPath;
    }

    public static string Io(string path) => Ext(Full(path));

    public static string Strip(string path)
    {
        if (path.StartsWith(UncPrefix, StringComparison.Ordinal)) return @"\\" + path[UncPrefix.Length..];
        if (path.StartsWith(FilePrefix, StringComparison.Ordinal)) return path[FilePrefix.Length..];
        return path;
    }
}

public enum PathRejection
{
    None = 0,
    Empty,

    Rooted,

    Traversal,

    IllegalCharacter,

    ReservedName,

    TrailingSpaceOrDot,

    EscapesRoot,

    ReparsePointInPath,
}

public static class PathSafety
{
    private static readonly SearchValues<char> Illegal =
        SearchValues.Create("<>:\"|?*\0\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D" +
                            "\u000E\u000F\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B" +
                            "\u001C\u001D\u001E\u001F");

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> ReservedDeviceNames =
        ((string[])[
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        ]).ToFrozenSet(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    // 将不可信路径规范为不能逃逸安装根目录的清单路径。
    public static bool TryNormalise(string? candidate, out string normalised, out PathRejection rejection)
    {
        normalised = "";

        if (string.IsNullOrWhiteSpace(candidate))
        {
            rejection = PathRejection.Empty;
            return false;
        }

        var raw = candidate.Replace('\\', '/');

        // 拒绝 Unix 根路径、盘符路径和 UNC 路径。
        if (raw.StartsWith('/') || (raw.Length >= 2 && raw[1] == ':'))
        {
            rejection = PathRejection.Rooted;
            return false;
        }

        var builder = new StringBuilder(Math.Min(raw.Length, 256));
        ReadOnlySpan<char> path = raw;
        foreach (var range in path.Split('/'))
        {
            var segment = path[range];
            if (segment.IsEmpty || segment is ".") continue;

            if (segment is "..")
            {
                rejection = PathRejection.Traversal;
                return false;
            }

            if (segment.ContainsAny(Illegal))
            {
                rejection = PathRejection.IllegalCharacter;
                return false;
            }

            if (segment[^1] is ' ' or '.')
            {
                rejection = PathRejection.TrailingSpaceOrDot;
                return false;
            }

            var stem = segment;
            var dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem[..dot];
            if (ReservedDeviceNames.Contains(stem))
            {
                rejection = PathRejection.ReservedName;
                return false;
            }

            if (builder.Length > 0) builder.Append('/');
            builder.Append(segment);
        }

        if (builder.Length == 0)
        {
            rejection = PathRejection.Empty;
            return false;
        }

        normalised = builder.ToString();
        rejection = PathRejection.None;
        return true;
    }

    // 解析完整路径，并拒绝目录联接或符号链接造成的越界。
    public static bool TryResolve(
        string rootFullPath,
        string? candidate,
        out string fullPath,
        out string relativePath,
        out PathRejection rejection,
        HashSet<string>? checkedAncestors = null)
    {
        fullPath = "";

        if (!TryNormalise(candidate, out relativePath, out rejection)) return false;

        var root = Path.TrimEndingDirectorySeparator(rootFullPath);
        var combined = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));

        // GetFullPath 会折叠 ..，这里再确认结果仍位于根目录内。
        var boundary = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
        {
            rejection = PathRejection.EscapesRoot;
            return false;
        }

        if (!AncestorsAreReal(root, combined, checkedAncestors))
        {
            rejection = PathRejection.ReparsePointInPath;
            return false;
        }

        fullPath = combined;
        rejection = PathRejection.None;
        return true;
    }

    private static bool AncestorsAreReal(string root, string target, HashSet<string>? cache)
    {
        List<string>? verified = null;
        var dir = Path.GetDirectoryName(target);
        while (dir is not null && dir.Length > root.Length)
        {
            if (cache?.Contains(dir) == true) break;

            try
            {
                var attributes = File.GetAttributes(LongPath.Ext(dir));
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return false;
                if (cache is not null) (verified ??= []).Add(dir);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            dir = Path.GetDirectoryName(dir);
        }

        // 整条目录链通过检查后才能提交缓存。缺失的目录留待创建后再检查。
        if (verified is not null) cache!.UnionWith(verified);
        return true;
    }
}
