namespace HyperSDK.Games;

public sealed record GameRegistryOptions
{
    public static GameRegistryOptions Default { get; } = new();

    public bool DiscoverOfficialInstallation { get; init; } = true;

    public bool MeasureSizes { get; init; } = true;

    public IReadOnlyList<string> AdditionalRoots { get; init; } = [];

    public IReadOnlyList<string>? OfficialLauncherRoots { get; init; }
}
