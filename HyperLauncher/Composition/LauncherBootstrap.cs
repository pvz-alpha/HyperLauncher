using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.Composition;

public static class LauncherBootstrap
{

    private const string OfficialAppCode = "abyezz16bplucfyt";

    private const string OfficialChannelId = "1";

    public static BootstrapContext Create()
    {
        var data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HyperLauncher");

        Directory.CreateDirectory(data);

        return new BootstrapContext
        {
            AppCode = OfficialAppCode,
            Channel = LauncherChannel.Official,
            Region = LauncherRegion.China,
            DeviceId = ResolveDeviceId(data),
            DataDirectory = data,
            CacheDirectory = Path.Combine(data, "Cache"),
            LauncherVersion = typeof(LauncherBootstrap).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            OfficialIdentityKey = OfficialIdentity(OfficialAppCode, OfficialChannelId, "cn"),
        };
    }

    private static string ResolveDeviceId(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "device-id");

        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length is > 0 and <= 64) return existing;
            }

            var generated = Guid.NewGuid().ToString("N");
            File.WriteAllText(path, generated);
            return generated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {

            return Guid.NewGuid().ToString("N");
        }
    }

    private static string OfficialIdentity(string appCode, string channelId, string region)
    {
        var seed = (appCode + channelId + region).ToLowerInvariant();
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(seed));

        var text = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return text.ToString();
    }
}
