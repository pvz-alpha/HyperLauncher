using HyperSDK.Abstractions;
using HyperSDK.Fakes;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GameRegistryRootDiscoveryTests
{
    [Fact]
    public async Task GroupsMultipleChannelInstallsByAppCode()
    {
        var parent = Path.Combine(Path.GetTempPath(), "HyperLauncher-RegistryTests", Guid.NewGuid().ToString("N"));
        var official = Path.Combine(parent, "official");
        var bilibili = Path.Combine(parent, "bilibili");
        var settings = new FakeSettingsService();

        try
        {
            await WriteChannelInstallAsync(official, "1", "1");
            await WriteChannelInstallAsync(bilibili, "2", "2");

            using var registry = new GameRegistry(
                new BootstrapContext(), settings,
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
                new[] { official, bilibili },
                StringComparer.OrdinalIgnoreCase);

            Assert.True(await registry.SelectInstallationAsync("GzD1CpaWgmSq1wew", "2:2"));
            Assert.Equal(bilibili, registry.Find("GzD1CpaWgmSq1wew")?.InstallPath, ignoreCase: true);
            Assert.Equal("2:2", settings.GetGame("GzD1CpaWgmSq1wew").ServerId);
        }
        finally
        {
            DeleteDirectory(parent);
        }
    }

    [Fact]
    public async Task RestoresSelectedChannelAfterRefreshUsingFriendlyChannelId()
    {
        var parent = Path.Combine(Path.GetTempPath(), "HyperLauncher-RegistryTests", Guid.NewGuid().ToString("N"));
        var official = Path.Combine(parent, "official");
        var bilibili = Path.Combine(parent, "bilibili");
        var settings = new FakeSettingsService();

        try
        {
            await WriteChannelInstallAsync(official, "1", "1");
            await WriteChannelInstallAsync(bilibili, "2", "2");
            await settings.UpdateGameAsync("GzD1CpaWgmSq1wew", current => current with
            {
                AppCode = "GzD1CpaWgmSq1wew",
                InstallPath = bilibili,
                ServerId = "bilibili",
            });

            using var registry = new GameRegistry(
                new BootstrapContext(), settings,
                new GameRegistryOptions
                {
                    DiscoverOfficialInstallation = false,
                    MeasureSizes = false,
                    AdditionalRoots = [parent],
                });
            await registry.RefreshAsync();

            Assert.Equal(bilibili, registry.Find("GzD1CpaWgmSq1wew")?.InstallPath, ignoreCase: true);
        }
        finally
        {
            DeleteDirectory(parent);
        }
    }

    [Fact]
    public async Task DiscoversUnregisteredInstallUnderDefaultRoot()
    {
        var appCode = "default-" + Guid.NewGuid().ToString("N");
        var gameRoot = Path.Combine(InstallLocations.DefaultParentRoot, appCode);

        try
        {
            await WriteInstallStateAsync(gameRoot, appCode);

            using var registry = CreateRegistry(new FakeSettingsService());
            await registry.RefreshAsync();

            Assert.Equal(Path.GetFullPath(gameRoot), registry.Find(appCode)?.InstallPath);
        }
        finally
        {
            DeleteDirectory(gameRoot);
        }
    }

    [Fact]
    public async Task DiscoversUnregisteredInstallUnderConfiguredRoot()
    {
        var parent = Path.Combine(Path.GetTempPath(), "HyperLauncher-RegistryTests", Guid.NewGuid().ToString("N"));
        var appCode = "configured-" + Guid.NewGuid().ToString("N");
        var gameRoot = Path.Combine(parent, appCode);
        var settings = new FakeSettingsService();

        try
        {
            await settings.UpdateLauncherAsync(current => current with { InstallRoot = parent });
            await WriteInstallStateAsync(gameRoot, appCode);

            using var registry = CreateRegistry(settings);
            await registry.RefreshAsync();

            Assert.Equal(Path.GetFullPath(gameRoot), registry.Find(appCode)?.InstallPath);
        }
        finally
        {
            DeleteDirectory(parent);
        }
    }

    private static GameRegistry CreateRegistry(ISettingsService settings) =>
        new(
            new BootstrapContext(),
            settings,
            new GameRegistryOptions
            {
                DiscoverOfficialInstallation = false,
                MeasureSizes = false,
            });

    private static async Task WriteInstallStateAsync(string gameRoot, string appCode)
    {
        Directory.CreateDirectory(gameRoot);
        await new InstallStateStore(gameRoot).SaveAsync(new InstallStateDocument
        {
            AppCode = appCode,
            InstallRoot = gameRoot,
            Version = "1.0.0",
        });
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
