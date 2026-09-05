using HyperSDK.Abstractions;
using HyperSDK.Storage;
using Xunit;

namespace HyperSDK.Tests.Storage;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task InjectionSettingsRoundTripPerGameAppCode()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var firstPath = Path.Combine(root, "first.dll");
            var secondPath = Path.Combine(root, "second.dll");
            using (var service = new SettingsService(new BootstrapContext { DataDirectory = root }))
            {
                await service.UpdateGameAsync("game-a", settings => settings with
                {
                    Injection = new GameInjectionSettings
                    {
                        Enabled = true,
                        Method = InjectionMethod.ThreadContext,
                        DllPaths = [firstPath, secondPath],
                    },
                });
                await service.UpdateGameAsync("game-b", settings => settings with
                {
                    Injection = new GameInjectionSettings
                    {
                        Enabled = false,
                        Method = InjectionMethod.RemoteThread,
                        DllPaths = [secondPath],
                    },
                });
                await service.FlushAsync();
            }

            using var reloaded = new SettingsService(new BootstrapContext { DataDirectory = root });
            await reloaded.LoadAsync();

            var first = reloaded.GetGame("game-a");
            var second = reloaded.GetGame("game-b");
            Assert.True(first.Injection.Enabled);
            Assert.Equal(InjectionMethod.ThreadContext, first.Injection.Method);
            Assert.Equal([firstPath, secondPath], first.Injection.DllPaths);
            Assert.False(second.Injection.Enabled);
            Assert.Equal(InjectionMethod.RemoteThread, second.Injection.Method);
            Assert.Equal([secondPath], second.Injection.DllPaths);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task ExplicitFlushPropagatesWriteFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        var blockedDirectory = Path.Combine(root, "blocked");

        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(blockedDirectory, "not a directory");

        try
        {
            using var service = new SettingsService(new BootstrapContext
            {
                DataDirectory = blockedDirectory,
            });

            await service.UpdateLauncherAsync(settings => settings with { RunAtLogin = true });

            await Assert.ThrowsAsync<IOException>(() => service.FlushAsync());
            Assert.True(service.Launcher.RunAtLogin);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
