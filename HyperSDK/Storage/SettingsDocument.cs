using HyperSDK.Abstractions;

namespace HyperSDK.Storage;

internal sealed record SettingsDocument
{

    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public LauncherSettings Launcher { get; init; } = new();

    public Dictionary<string, GameSettings> Games { get; init; } = [];
}
