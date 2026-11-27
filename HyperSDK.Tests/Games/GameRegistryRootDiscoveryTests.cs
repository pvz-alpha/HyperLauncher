using HyperSDK.Content;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using HyperSDK.Storage;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GameRegistryRootDiscoveryTests
{
    [Fact]
    public async Task GroupsMultipleChannelInstallsByAppCode()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-RegistryTests", Guid.NewGuid().ToString("N"));
        var parent = Path.Combine(root, "games");
        var official = Path.Combine(parent, "official");
        var bilibili = Path.Combine(parent, "bilibili");
        // 将设置目录与安装扫描根目录隔离，避免设置文件落盘影响 AdditionalRoots 探测。
        var bootstrap = new BootstrapContext { DataDirectory = Path.Combine(root, "data") };

        try
        {
            await WriteChannelInstallAsync(official, "1", "1");
            await WriteChannelInstallAsync(bilibili, "2", "2");

            using var settings = new SettingsService(bootstrap);
            using var registry = new GameRegistry(
                bootstrap, settings,
                new GameRegistryOptions
                {
                    DiscoverOfficialInstallation = false,
                    MeasureSizes = false,
                    AdditionalRoots = [parent],
                });
            await registry.RefreshAsync();

            var game = registry.Find("GzD1CpaWgmSq1wew");
            Assert.NotNull(game);
            Assert.Single(registry.Current);
            Assert.Equal(2, game.Installations.Count);
            Assert.Contains(
                game.InstallPath,
                [official, bilibili],
                StringComparer.OrdinalIgnoreCase);

            Assert.True(await registry.SelectInstallationAsync("GzD1CpaWgmSq1wew", "2:2"));
            Assert.Equal(bilibili, registry.Find("GzD1CpaWgmSq1wew")?.InstallPath, ignoreCase: true);
            Assert.Equal("2:2", settings.GetGame("GzD1CpaWgmSq1wew").ServerId);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task DiscoversUnregisteredInstallUnderConfiguredRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperLauncher-RegistryTests", Guid.NewGuid().ToString("N"));
        var parent = Path.Combine(root, "games");
        var appCode = "configured-" + Guid.NewGuid().ToString("N");
        var gameRoot = Path.Combine(parent, appCode);
        var bootstrap = new BootstrapContext { DataDirectory = Path.Combine(root, "data") };

        try
        {
            using var settings = new SettingsService(bootstrap);
            await settings.UpdateLauncherAsync(current => current with { InstallRoot = parent });
            await WriteGameConfigAsync(gameRoot, appCode);

            using var registry = CreateRegistry(bootstrap, settings);
            await registry.RefreshAsync();

            Assert.Equal(Path.GetFullPath(gameRoot), registry.Find(appCode)?.InstallPath);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static GameRegistry CreateRegistry(BootstrapContext bootstrap, ISettingsService settings) =>
        new(
            bootstrap,
            settings,
            new GameRegistryOptions
            {
                DiscoverOfficialInstallation = false,
                MeasureSizes = false,
            });

    private static async Task WriteGameConfigAsync(string gameRoot, string appCode)
    {
        Directory.CreateDirectory(gameRoot);
        var config = Encoding.UTF8.GetBytes($"[Game]\nappcode={appCode}\nversion=1.0.0\n");
        await File.WriteAllBytesAsync(Path.Combine(gameRoot, GameConfigReader.FileName), ManifestCrypto.Encrypt(config));
    }

    private static async Task WriteChannelInstallAsync(string root, string channel, string subChannel)
    {
        Directory.CreateDirectory(Path.Combine(root, "Arknights_Data"));
        await File.WriteAllTextAsync(Path.Combine(root, "Arknights.exe"), "test");
        var text = $"[Game]\nappcode=GzD1CpaWgmSq1wew\nchannel={channel}\nsub_channel={subChannel}\nversion=77.0.0\nentry=Arknights.exe\n";
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("c0f30e1ce763bbc21cc355a34303ac50399444bff68c4a22af398c0a166ee143");
        var encrypted = aes.EncryptCbc(
            Encoding.UTF8.GetBytes(text),
            Convert.FromHexString("33467861192750649501937264608400"),
            PaddingMode.PKCS7);
        await File.WriteAllBytesAsync(Path.Combine(root, GameConfigReader.FileName), encrypted);
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
