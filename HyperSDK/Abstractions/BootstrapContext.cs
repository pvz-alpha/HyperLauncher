using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;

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

    /// <summary>为指定数据目录和渠道构造启动器协议上下文。</summary>
    public static BootstrapContext Create(
        string dataDirectory, GameChannel channel, string launcherVersion = "1.0.0", string? deviceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcherVersion);
        if (deviceId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        var root = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(root);
        // 国服官服沿用启动器已保存的身份格式。
        var official = channel == GameChannel.Official;
        var appCode = official ? channel.LauncherAppCode.ToLowerInvariant() : channel.LauncherAppCode;

        return new BootstrapContext
        {
            AppCode = appCode,
            Channel = channel.Channel == GameChannel.Bilibili.Channel ? LauncherChannel.Bilibili : LauncherChannel.Official,
            SubChannel = official ? null : channel.LauncherSubChannel,
            Region = channel.Region,
            DeviceId = deviceId ?? ResolveDeviceId(root),
            DataDirectory = root,
            CacheDirectory = Path.Combine(root, "Cache"),
            LauncherVersion = launcherVersion,
            OfficialIdentityKey = GameConfigReader.DeriveUuid(appCode, channel.Channel,
                channel.Region == LauncherRegion.Global ? "sg" : "cn"),
        };
    }

    private static string ResolveDeviceId(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "device-id");
        var generated = Guid.NewGuid().ToString("N");

        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length is > 0 and <= 64) return existing;
            }

            File.WriteAllText(path, generated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 本次运行仍可使用临时设备标识。
        }

        return generated;
    }
}
