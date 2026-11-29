using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Storage;
using Iced.Intel;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GameInjectionTests
{
    [Theory]
    [InlineData("relative.dll")]
    [InlineData("   ")]
    [InlineData(@"C:\Windows\System32\notepad.exe")]
    [InlineData(@"C:\temp\payload.dll:stream.dll")]
    public void InvalidDllPathIsRejectedBeforeWin32Calls(string path)
    {
        var result = new WindowsGameInjectionService().Inject(
            processId: 424242,
            new GameInjectionSettings { Enabled = true, DllPaths = [path] });

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.FailedIndex);
        Assert.Equal(0, result.InjectedCount);
        Assert.Equal(87, result.Win32Error);
    }

    [Fact]
    public void SecondInvalidPathReportsZeroInjectedCount()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var validDll = Path.Combine(root, "first.dll");
            File.WriteAllBytes(validDll, [0x4D, 0x5A]);

            var result = new WindowsGameInjectionService().Inject(
                processId: 424242,
                new GameInjectionSettings
                {
                    Enabled = true,
                    DllPaths = [validDll, "relative.dll"],
                });

            Assert.False(result.Succeeded);
            Assert.Equal(1, result.FailedIndex);
            Assert.Equal(0, result.InjectedCount);
            Assert.Equal(87, result.Win32Error);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void DisabledOrInvalidArgumentsAreHandledWithoutWin32Calls()
    {
        var service = new WindowsGameInjectionService();

        var disabled = service.Inject(424242, new GameInjectionSettings { Enabled = false, DllPaths = ["relative.dll"] });
        Assert.True(disabled.Succeeded);
        Assert.Equal(0, disabled.InjectedCount);

        var badPid = service.Inject(0, new GameInjectionSettings { Enabled = true, DllPaths = ["relative.dll"] });
        Assert.False(badPid.Succeeded);
        Assert.Null(badPid.FailedIndex);
        Assert.Equal(87, badPid.Win32Error);

        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var validDll = Path.Combine(root, "stub.dll");
            File.WriteAllBytes(validDll, [0x4D, 0x5A]);

            var badMethod = service.Inject(
                processId: 424242,
                new GameInjectionSettings
                {
                    Enabled = true,
                    Method = (InjectionMethod)99,
                    DllPaths = [validDll],
                });
            Assert.False(badMethod.Succeeded);
            Assert.Null(badMethod.FailedIndex);
            Assert.Equal(87, badMethod.Win32Error);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void BuildRemoteCallCodeClearsDirectionFlagAndSpinsWithPause()
    {
        var code = WindowsGameInjectionService.BuildRemoteCallCode(
            loadLibrary: unchecked((nint)0x1111_2222_3333_4444),
            getLastError: unchecked((nint)0x5555_6666_7777_8888),
            path: unchecked((nuint)0x0000_0001_0000_0010),
            result: unchecked((nuint)0x0000_0001_0000_0000),
            done: unchecked((nuint)0x0000_0001_0000_000C));

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(code));
        List<Instruction> instructions = [];
        while (decoder.IP < (ulong)code.Length)
            instructions.Add(decoder.Decode());

        Assert.NotEmpty(instructions);
        Assert.Equal(Mnemonic.Cld, instructions[0].Mnemonic);
        Assert.Equal(Mnemonic.Sub, instructions[1].Mnemonic);
        Assert.Equal(2, instructions.Count(i => i.Mnemonic == Mnemonic.Call));
        Assert.Equal(Mnemonic.Pause, instructions[^2].Mnemonic);
        Assert.Equal(Mnemonic.Jmp, instructions[^1].Mnemonic);
        Assert.Equal(instructions[^2].IP, instructions[^1].NearBranchTarget);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchAsyncReturnsFailureWithoutThrowingWhenInjectionFails(bool throwException)
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var bootstrap = new BootstrapContext { DataDirectory = root };
            using var settings = new SettingsService(bootstrap);
            var injector = new FailingInjectionService(throwException);
            using var launcher = new GameProcessLauncher(bootstrap, settings, injection: injector);

            var installed = new InstalledGame
            {
                AppCode = "test_inject_fail",
                ExecutablePath = Path.Combine(Environment.SystemDirectory, "hostname.exe"),
                InstallPath = "",
            };
            var gameSettings = new GameSettings
            {
                AppCode = "test_inject_fail",
                Injection = new GameInjectionSettings
                {
                    Enabled = true,
                    DllPaths = [Path.Combine(root, "dummy.dll")],
                },
            };

            var result = await launcher.LaunchAsync(installed, gameSettings);

            Assert.False(result.Started);
            Assert.True(result.ProcessId is > 0);
            Assert.Equal(result.ProcessId, injector.LastProcessId);
            Assert.False(launcher.IsRunning("test_inject_fail"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task SettingsDeserializationNormalizesNullInjectionFields()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settingsPath = Path.Combine(root, "settings.json");
            await File.WriteAllTextAsync(settingsPath, """
                {
                  "games": {
                    "game-null-injection": {
                      "app_code": "game-null-injection",
                      "injection": null
                    },
                    "game-null-dlls": {
                      "app_code": "game-null-dlls",
                      "injection": {
                        "enabled": true,
                        "dll_paths": null
                      }
                    }
                  }
                }
                """);

            using var service = new SettingsService(new BootstrapContext { DataDirectory = root });
            await service.LoadAsync();

            var nullInjection = service.GetGame("game-null-injection");
            Assert.NotNull(nullInjection.Injection);
            Assert.False(nullInjection.Injection.Enabled);
            Assert.Empty(nullInjection.Injection.DllPaths);

            var nullDlls = service.GetGame("game-null-dlls");
            Assert.NotNull(nullDlls.Injection);
            Assert.True(nullDlls.Injection.Enabled);
            Assert.NotNull(nullDlls.Injection.DllPaths);
            Assert.Empty(nullDlls.Injection.DllPaths);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FailingInjectionService(bool throwException) : IGameInjectionService
    {
        public int LastProcessId { get; private set; }

        public GameInjectionResult Inject(int processId, GameInjectionSettings settings)
        {
            LastProcessId = processId;
            if (throwException) throw new InvalidOperationException("simulated injection failure");
            return new GameInjectionResult
            {
                Succeeded = false,
                FailedIndex = 0,
                Win32Error = 5,
                Error = "Access denied.",
            };
        }
    }
}
