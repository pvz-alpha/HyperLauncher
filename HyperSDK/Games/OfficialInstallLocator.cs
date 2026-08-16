using HyperSDK.Install;
using HyperSDK.Platform.Interop;

namespace HyperSDK.Games;

public static class OfficialInstallLocator
{

    public const string LauncherFolderName = "Hypergryph Launcher";

    public const string GamesFolderName = "games";

    private const string LauncherExeName = "Launcher.exe";

    private static readonly string[] BrandKeys =
    [
        @"Software\Hypergryph\Launcher",
        @"Software\GRYPHLINK\Launcher",
    ];

    private static readonly string[] InstallPathValueNames =
    [
        "install_path",

        "intall_path",
    ];

    private const string UninstallKeyPrefix =
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\";

    private static readonly string[] UninstallKeys =
    [
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
    ];

    private static readonly string[] UninstallLocationValues =
    [
        "InstallLocation",
        "DisplayIcon",
        "UninstallString",
    ];

    private static readonly string[] ProgramFilesVariables =
    [
        "ProgramFiles",
        "ProgramW6432",
        "ProgramFiles(x86)",
    ];

    public static IReadOnlyList<string> FindLauncherRoots(string? identityKey = null)
    {
        var roots = new List<string>();

        foreach (var brand in BrandKeys)
        {
            using var key = RegKey.Open(Advapi32.HkeyCurrentUser, brand);
            if (key is null) continue;

            foreach (var name in key.GetSubKeyNames())
            {
                using var product = key.OpenSubKey(name);
                if (product is null) continue;

                foreach (var value in InstallPathValueNames)
                    Add(roots, product.GetString(value));
            }
        }

        if (!string.IsNullOrWhiteSpace(identityKey))
        {
            using var uninstall = RegKey.LocalMachine(UninstallKeyPrefix + identityKey);
            Add(roots, uninstall?.GetString("InstallLocation"));
        }

        foreach (var guess in DefaultLocations())
            Add(roots, guess);

        if (roots.Count == 0)
        {
            foreach (var found in ScanUninstallEntries())
                Add(roots, found);
        }

        return roots;
    }

    private static IEnumerable<string> ScanUninstallEntries()
    {
        foreach (var root in (nint[])[Advapi32.HkeyLocalMachine, Advapi32.HkeyCurrentUser])
        {
            foreach (var path in UninstallKeys)
            {
                using var hive = RegKey.Open(root, path);
                if (hive is null) continue;

                foreach (var name in hive.GetSubKeyNames())
                {
                    using var entry = hive.OpenSubKey(name);
                    if (entry is null || !LooksLikeHypergryph(entry)) continue;

                    foreach (var value in UninstallLocationValues)
                    {
                        var candidate = DirectoryOf(entry.GetString(value));
                        if (candidate is not null) yield return candidate;
                    }
                }
            }
        }
    }

    private static bool LooksLikeHypergryph(RegKey entry)
    {
        foreach (var value in (string[])["Publisher", "DisplayName"])
        {
            var text = entry.GetString(value);
            if (string.IsNullOrEmpty(text)) continue;

            if (text.Contains("Hypergryph", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("GRYPHLINK", StringComparison.OrdinalIgnoreCase) ||
                text.Contains('鹰'))
            {
                return true;
            }
        }

        return false;
    }

    private static string? DirectoryOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var text = value.Trim();
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            if (close <= 1) return null;
            text = text[1..close];
        }

        var comma = text.LastIndexOf(',');
        if (comma > 0 && text.AsSpan(comma + 1).TrimStart() is { Length: > 0 } tail &&
            int.TryParse(tail, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            text = text[..comma];
        }

        try
        {
            if (Directory.Exists(LongPath.Io(text))) return text;
            return Path.GetDirectoryName(LongPath.Full(text));
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
        catch (IOException) { return null; }
    }

    public static IReadOnlyList<string> EnumerateGameDirectories(string launcherRoot)
    {
        var games = Path.Combine(launcherRoot, GamesFolderName);
        if (!DurableFile.DirectoryExists(games)) return [];

        try
        {
            return [.. Directory.EnumerateDirectories(LongPath.Io(games))];
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public static bool IsLauncherRoot(string directory) =>
        DurableFile.Exists(Path.Combine(directory, LauncherExeName)) ||
        DurableFile.DirectoryExists(Path.Combine(directory, GamesFolderName));

    private static IEnumerable<string> DefaultLocations()
    {
        foreach (var variable in ProgramFilesVariables)
        {
            var programFiles = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrEmpty(programFiles))
                yield return Path.Combine(programFiles, LauncherFolderName);
        }

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (var drive in drives)
        {
            bool usable;
            try { usable = drive.DriveType == DriveType.Fixed && drive.IsReady; }
            catch (IOException) { continue; }

            if (usable) yield return Path.Combine(drive.RootDirectory.FullName, "Program Files", LauncherFolderName);
        }
    }

    private static void Add(List<string> roots, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return;

        string full;
        try { full = LongPath.Full(candidate); }
        catch (ArgumentException) { return; }
        catch (NotSupportedException) { return; }
        catch (PathTooLongException) { return; }

        if (roots.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
        if (!DurableFile.DirectoryExists(full) || !IsLauncherRoot(full)) return;

        roots.Add(full);
    }
}
