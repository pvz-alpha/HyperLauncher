using HyperSDK.Abstractions;
using HyperSDK.Fakes;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GameRegistryRootDiscoveryTests
{
    [Fact]
    public async Task DiscoversUnregisteredInstallUnderDefaultRoot()
    {
        var uuid = "default-" + Guid.NewGuid().ToString("N");
        var gameRoot = Path.Combine(InstallLocations.DefaultParentRoot, uuid);

        try
        {
            await WriteInstallStateAsync(gameRoot, uuid);

            using var registry = CreateRegistry(new FakeSettingsService());
            await registry.RefreshAsync();

            Assert.Equal(Path.GetFullPath(gameRoot), registry.Find(uuid)?.InstallPath);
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
        var uuid = "configured-" + Guid.NewGuid().ToString("N");
        var gameRoot = Path.Combine(parent, uuid);
        var settings = new FakeSettingsService();

        try
        {
            await settings.UpdateLauncherAsync(current => current with { InstallRoot = parent });
            await WriteInstallStateAsync(gameRoot, uuid);

            using var registry = CreateRegistry(settings);
            await registry.RefreshAsync();

            Assert.Equal(Path.GetFullPath(gameRoot), registry.Find(uuid)?.InstallPath);
        }
        finally
        {
            DeleteDirectory(parent);
        }
    }

    private static GameRegistry CreateRegistry(ISettingsService settings) =>
        new(
            new BootstrapContext(),
            static () => null,
            settings,
            new GameRegistryOptions
            {
                DiscoverOfficialInstallation = false,
                MeasureSizes = false,
            });

    private static async Task WriteInstallStateAsync(string gameRoot, string uuid)
    {
        Directory.CreateDirectory(gameRoot);
        await new InstallStateStore(gameRoot).SaveAsync(new InstallStateDocument
        {
            GameId = uuid,
            InstallRoot = gameRoot,
            Version = "1.0.0",
        });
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
