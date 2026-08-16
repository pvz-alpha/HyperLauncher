using HyperSDK.Install;

namespace HyperSDK.Storage;

public static class StoragePaths
{

    public const string SettingsFileName = "settings.json";

    public const string CorruptSuffix = ".corrupt";

    public static string SettingsFile(string dataDirectory) =>
        Path.Combine(Resolve(dataDirectory), SettingsFileName);

    public static string CorruptSettingsFile(string dataDirectory) =>
        SettingsFile(dataDirectory) + CorruptSuffix;

    public static string Resolve(string? dataDirectory) =>
        string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HyperLauncher")
            : LongPath.Full(dataDirectory);
}
