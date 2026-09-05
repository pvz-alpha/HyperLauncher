using System.Security.Cryptography;
using System.Text;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.Cli.Composition;

internal static class CliBootstrap
{
    public static BootstrapContext Create()
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperLauncher");
        Directory.CreateDirectory(data);
        const string appCode = "abyezz16bplucfyt";
        var devicePath = Path.Combine(data, "device-id");
        var device = File.Exists(devicePath) ? File.ReadAllText(devicePath).Trim() : string.Empty;
        if (device.Length is < 1 or > 64)
        {
            device = Guid.NewGuid().ToString("N");
            try { File.WriteAllText(devicePath, device); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var digest = MD5.HashData(Encoding.UTF8.GetBytes((appCode + "1cn").ToLowerInvariant()));
        return new BootstrapContext
        {
            AppCode = appCode,
            Channel = LauncherChannel.Official,
            Region = LauncherRegion.China,
            DeviceId = device,
            DataDirectory = data,
            CacheDirectory = Path.Combine(data, "Cache"),
            LauncherVersion = "1.0.0",
            OfficialIdentityKey = Convert.ToHexString(digest).ToLowerInvariant(),
        };
    }
}
