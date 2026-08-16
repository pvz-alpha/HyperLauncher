using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public sealed record BootstrapContext
{

    public string AppCode { get; init; } = "";

    public LauncherChannel Channel { get; init; } = LauncherChannel.Official;

    public string? SubChannel { get; init; }

    public LauncherRegion Region { get; init; } = LauncherRegion.China;

    public string DeviceId { get; init; } = "";

    public string DataDirectory { get; init; } = "";

    public string CacheDirectory { get; init; } = "";

    public string LauncherVersion { get; init; } = "1.0.0";

    public string? OfficialIdentityKey { get; init; }
}
