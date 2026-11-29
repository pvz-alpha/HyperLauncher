using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Storage;
using ReactiveUI.Primitives;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GamesExeLaunchTests
{
    [Fact]
    public void OnlyEndfieldSupportsGamesExeLaunch()
    {
        var endfield = KnownGames.ByProductName("Endfield");
        var arknights = KnownGames.ByProductName("Arknights");
        var popucom = KnownGames.ByProductName("POPUCOM");

        Assert.NotNull(endfield);
        Assert.True(endfield.SupportsGamesExeLaunch);
        Assert.NotNull(arknights);
        Assert.False(arknights.SupportsGamesExeLaunch);
        Assert.NotNull(popucom);
        Assert.False(popucom.SupportsGamesExeLaunch);
    }

    [Fact]
    public void StageGamesExeCopiesWithoutModifyingOriginalAndUpdatesOnChange()
    {
        var root = CreateTempDirectory();
        try
        {
            var gameDir = Path.Combine(root, "game");
            var launcherDir = Path.Combine(root, "launcher");
            Directory.CreateDirectory(gameDir);

            var source = Path.Combine(gameDir, "PlatformProcess.exe");
            File.WriteAllBytes(source, [0x4D, 0x5A, 0x01, 0x02]);

            var staged = GamesExeParentLauncher.StageGamesExe(source, launcherDir);
            Assert.Equal(Path.Combine(launcherDir, "Games.exe"), staged);
            Assert.True(File.Exists(source));
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(staged));

            // 同内容再次调用应直接复用，不改写文件时间戳。
            var firstWrite = File.GetLastWriteTimeUtc(staged);
            var reused = GamesExeParentLauncher.StageGamesExe(source, launcherDir);
            Assert.Equal(staged, reused);
            Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(staged));

            // 源文件更新后应刷新副本。
            File.WriteAllBytes(source, [0x4D, 0x5A, 0x09, 0x08, 0x07]);
            _ = GamesExeParentLauncher.StageGamesExe(source, launcherDir);
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(staged));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task LaunchAsyncWithGamesExeSetsParentProcessPassesArgsRunsInjectionAndExitsParent()
    {
        var root = CreateTempDirectory();
        try
        {
            var dataDir = Path.Combine(root, "data");
            var gameDir = Path.Combine(root, "game");
            var launcherDir = Path.Combine(root, "launcher");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(gameDir);
            Directory.CreateDirectory(launcherDir);

            var targetExe = Path.Combine(gameDir, "Endfield.exe");
            var platformProcess = Path.Combine(gameDir, "PlatformProcess.exe");
            var dummyDll = Path.Combine(root, "mod.dll");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), targetExe);
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), platformProcess);
            File.WriteAllBytes(dummyDll, [0x4D, 0x5A]);

            var bootstrap = new BootstrapContext { DataDirectory = dataDir };
            using var settings = new SettingsService(bootstrap);
            var probe = new ParentInspectingInjectionService(shouldSucceed: true);
            using var launcher = new GameProcessLauncher(
                bootstrap,
                settings,
                profile: GameLaunchProfile.Default with
                {
                    LanguageSwitch = "",
                    TrackingCodeSwitch = "",
                    SubChannelSwitch = "",
                    DirectX11Switch = "/c",
                    VulkanSwitch = "/c",
                },
                injection: probe)
            {
                GamesExeDirectoryOverride = launcherDir,
                DetachGamesExeChildConsole = true,
            };

            var endfield = KnownGames.ByProductName("Endfield")!;
            var installed = new InstalledGame
            {
                AppCode = endfield.AppCode,
                InstallPath = gameDir,
                ExecutablePath = targetExe,
            };
            var gameSettings = new GameSettings
            {
                AppCode = endfield.AppCode,
                RenderMode = RenderMode.DirectX11,
                LaunchArguments = "ping -n 10 127.0.0.1 >nul",
                UseGamesExeLaunch = true,
                Injection = new GameInjectionSettings
                {
                    Enabled = true,
                    DllPaths = [dummyDll],
                },
            };

            var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = launcher.Exited.Subscribe(code => _ = exited.TrySetResult(code));

            var result = await launcher.LaunchAsync(installed, gameSettings);

            try
            {
                Assert.True(result.Started, result.Error);
                Assert.Equal(probe.ObservedProcessId, result.ProcessId);
                Assert.NotNull(result.CommandLine);
                Assert.Contains("/c", result.CommandLine, StringComparison.Ordinal);
                Assert.Contains("ping -n 10 127.0.0.1 >nul", result.CommandLine, StringComparison.Ordinal);

                var expectedGamesExe = Path.Combine(launcherDir, "Games.exe");
                Assert.True(File.Exists(expectedGamesExe));
                Assert.True(File.Exists(platformProcess));
                Assert.True(probe.ObservedParentId > 0);
                Assert.NotEqual(Environment.ProcessId, probe.ObservedParentId);
                Assert.Equal(expectedGamesExe, probe.ObservedParentPath, StringComparer.OrdinalIgnoreCase);

                // 游戏运行期间，Games.exe 保持挂起存活。
                Assert.True(IsProcessAlive(result.ProcessId!.Value));
                Assert.True(IsProcessAlive(probe.ObservedParentId));

                // 游戏退出后，挂起的 Games.exe 自动结束。
                TryKill(result.ProcessId.Value);
                Assert.Equal(endfield.AppCode, await exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(IsProcessAlive(probe.ObservedParentId));
            }
            finally
            {
                if (result.ProcessId is > 0)
                    TryKill(result.ProcessId.Value);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DisposingLauncherTerminatesSuspendedGamesExeWithoutKillingGame()
    {
        var root = CreateTempDirectory();
        var launchedPid = 0;
        try
        {
            var dataDir = Path.Combine(root, "data");
            var gameDir = Path.Combine(root, "game");
            var launcherDir = Path.Combine(root, "launcher");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(gameDir);
            Directory.CreateDirectory(launcherDir);

            var targetExe = Path.Combine(gameDir, "Endfield.exe");
            var platformProcess = Path.Combine(gameDir, "PlatformProcess.exe");
            var dummyDll = Path.Combine(root, "mod.dll");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), targetExe);
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), platformProcess);
            File.WriteAllBytes(dummyDll, [0x4D, 0x5A]);

            var bootstrap = new BootstrapContext { DataDirectory = dataDir };
            using var settings = new SettingsService(bootstrap);
            var probe = new ParentInspectingInjectionService(shouldSucceed: true);
            var launcher = new GameProcessLauncher(
                bootstrap,
                settings,
                profile: GameLaunchProfile.Default with
                {
                    LanguageSwitch = "",
                    TrackingCodeSwitch = "",
                    SubChannelSwitch = "",
                    DirectX11Switch = "/c",
                    VulkanSwitch = "/c",
                },
                injection: probe)
            {
                GamesExeDirectoryOverride = launcherDir,
                DetachGamesExeChildConsole = true,
            };

            var endfield = KnownGames.ByProductName("Endfield")!;
            var result = await launcher.LaunchAsync(
                new InstalledGame
                {
                    AppCode = endfield.AppCode,
                    InstallPath = gameDir,
                    ExecutablePath = targetExe,
                },
                new GameSettings
                {
                    AppCode = endfield.AppCode,
                    LaunchArguments = "ping -n 10 127.0.0.1 >nul",
                    UseGamesExeLaunch = true,
                    Injection = new GameInjectionSettings
                    {
                        Enabled = true,
                        DllPaths = [dummyDll],
                    },
                });

            Assert.True(result.Started, result.Error);
            launchedPid = result.ProcessId!.Value;
            Assert.True(IsProcessAlive(launchedPid));
            Assert.True(IsProcessAlive(probe.ObservedParentId));

            // 模拟启动器退出：挂起的 Games.exe 被结束，但游戏进程本身不受影响。
            launcher.Dispose();

            Assert.False(IsProcessAlive(probe.ObservedParentId));
            Assert.True(IsProcessAlive(launchedPid));
        }
        finally
        {
            if (launchedPid > 0) TryKill(launchedPid);
            TryDelete(root);
        }
    }

    [Fact]
    public async Task LaunchAsyncWithGamesExeTerminatesBothGameAndParentWhenInjectionFails()
    {
        var root = CreateTempDirectory();
        try
        {
            var dataDir = Path.Combine(root, "data");
            var gameDir = Path.Combine(root, "game");
            var launcherDir = Path.Combine(root, "launcher");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(gameDir);
            Directory.CreateDirectory(launcherDir);

            var targetExe = Path.Combine(gameDir, "Endfield.exe");
            var platformProcess = Path.Combine(gameDir, "PlatformProcess.exe");
            var dummyDll = Path.Combine(root, "mod.dll");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), targetExe);
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), platformProcess);
            File.WriteAllBytes(dummyDll, [0x4D, 0x5A]);

            var bootstrap = new BootstrapContext { DataDirectory = dataDir };
            using var settings = new SettingsService(bootstrap);
            var probe = new ParentInspectingInjectionService(shouldSucceed: false);
            using var launcher = new GameProcessLauncher(
                bootstrap,
                settings,
                profile: GameLaunchProfile.Default with
                {
                    LanguageSwitch = "",
                    TrackingCodeSwitch = "",
                    SubChannelSwitch = "",
                    DirectX11Switch = "/c",
                    VulkanSwitch = "/c",
                },
                injection: probe)
            {
                GamesExeDirectoryOverride = launcherDir,
                DetachGamesExeChildConsole = true,
            };

            var endfield = KnownGames.ByProductName("Endfield")!;
            var installed = new InstalledGame
            {
                AppCode = endfield.AppCode,
                InstallPath = gameDir,
                ExecutablePath = targetExe,
            };
            var gameSettings = new GameSettings
            {
                AppCode = endfield.AppCode,
                LaunchArguments = "ping -n 6 127.0.0.1 >nul",
                UseGamesExeLaunch = true,
                Injection = new GameInjectionSettings
                {
                    Enabled = true,
                    DllPaths = [dummyDll],
                },
            };

            var result = await launcher.LaunchAsync(installed, gameSettings);

            Assert.False(result.Started);
            Assert.True(probe.ObservedProcessId > 0);
            Assert.True(probe.ObservedParentId > 0);
            Assert.False(IsProcessAlive(probe.ObservedProcessId));
            Assert.False(IsProcessAlive(probe.ObservedParentId));
            Assert.False(launcher.IsRunning(endfield.AppCode));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task LaunchAsyncWithGamesExeFailsCleanlyWhenPlatformProcessIsMissing()
    {
        var root = CreateTempDirectory();
        try
        {
            var dataDir = Path.Combine(root, "data");
            var gameDir = Path.Combine(root, "game");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(gameDir);

            var targetExe = Path.Combine(gameDir, "Endfield.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), targetExe);

            var bootstrap = new BootstrapContext { DataDirectory = dataDir };
            using var settings = new SettingsService(bootstrap);
            using var launcher = new GameProcessLauncher(bootstrap, settings)
            {
                GamesExeDirectoryOverride = Path.Combine(root, "launcher"),
            };

            var endfield = KnownGames.ByProductName("Endfield")!;
            var result = await launcher.LaunchAsync(
                new InstalledGame
                {
                    AppCode = endfield.AppCode,
                    InstallPath = gameDir,
                    ExecutablePath = targetExe,
                },
                new GameSettings
                {
                    AppCode = endfield.AppCode,
                    UseGamesExeLaunch = true,
                });

            Assert.False(result.Started);
            Assert.Null(result.ProcessId);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task UseGamesExeLaunchSettingRoundTripsInSettingsService()
    {
        var root = CreateTempDirectory();
        try
        {
            var endfield = KnownGames.ByProductName("Endfield")!;
            using (var service = new SettingsService(new BootstrapContext { DataDirectory = root }))
            {
                await service.UpdateGameAsync(endfield.AppCode, current => current with { UseGamesExeLaunch = true });
                await service.FlushAsync();
            }

            using var reloaded = new SettingsService(new BootstrapContext { DataDirectory = root });
            await reloaded.LoadAsync();
            Assert.True(reloaded.GetGame(endfield.AppCode).UseGamesExeLaunch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string CreateTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void TryKill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(2_000);
        }
        catch (Exception)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ParentInspectingInjectionService(bool shouldSucceed) : IGameInjectionService
    {
        public int ObservedProcessId { get; private set; }

        public int ObservedParentId { get; private set; }

        public string? ObservedParentPath { get; private set; }

        public GameInjectionResult Inject(int processId, GameInjectionSettings settings)
        {
            ObservedProcessId = processId;
            ObservedParentId = GetParentProcessId(processId);
            if (ObservedParentId > 0)
                ObservedParentPath = QueryImagePath(ObservedParentId);

            return shouldSucceed
                ? GameInjectionResult.Success(settings.DllPaths.Count)
                : new GameInjectionResult { Succeeded = false, FailedIndex = 0, Error = "simulated failure" };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public nint Reserved1;
            public nint PebBaseAddress;
            public nint Reserved2_0;
            public nint Reserved2_1;
            public nint UniqueProcessId;
            public nint InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            nint processHandle,
            int processInformationClass,
            ref ProcessBasicInformation processInformation,
            int processInformationLength,
            out int returnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(
            nint processHandle,
            uint flags,
            [Out] char[] exeName,
            ref uint size);

        private static string? QueryImagePath(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                var buffer = new char[1024];
                var size = (uint)buffer.Length;
                return QueryFullProcessImageNameW(process.Handle, 0, buffer, ref size)
                    ? new string(buffer, 0, (int)size)
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int GetParentProcessId(int processId)
        {
            using var process = Process.GetProcessById(processId);
            var info = new ProcessBasicInformation();
            var status = NtQueryInformationProcess(
                process.Handle,
                0,
                ref info,
                Marshal.SizeOf<ProcessBasicInformation>(),
                out _);
            return status == 0 ? checked((int)info.InheritedFromUniqueProcessId) : 0;
        }
    }
}
