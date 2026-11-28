using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Games;
using HyperSDK.Platform.Interop;

namespace HyperSDK.Install;

internal static class GameUninstallComponent
{
    private const string EndfieldComponent = "AntiCheatExpert/ACE-Setup64.exe";
    private const string EndfieldPublisher = "ACEVILLE PTE LTD";

    public static async Task RunAsync(string root, CancellationToken ct)
    {
        if (!PathSafety.TryResolve(root, GameConfigReader.FileName, out _, out _, out _) ||
            !OfficialStaging.IsPlain(root, FileAttributes.Directory)) return;
        var config = await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false);
        if (config is null || KnownGames.ByAppCode(config.AppCode) is not { ProductName: "Endfield" } ||
            Parse(config.UninstallOptions) is not { Path: { } relative, Arguments: "-q" } ||
            !PathSafety.TryNormalise(relative, out var path, out _) ||
            !path.Equals(EndfieldComponent, StringComparison.OrdinalIgnoreCase)) return;

        if (!PathSafety.TryResolve(root, EndfieldComponent, out var executable, out _, out _))
            throw new InstallException("The game uninstall component path is unsafe.");
        if (!DurableFile.Exists(executable)) return;
        if (!OfficialStaging.IsPlain(executable, 0))
            throw new InstallException("The game uninstall component path is unsafe.");

        try
        {
            Process? process;
            // 保持文件只读共享，避免在签名验证和启动之间替换文件。
            using (File.Open(LongPath.Io(executable), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!Authenticode.HasTrustedPublisher(LongPath.Io(executable), EndfieldPublisher))
                    throw new InstallException("The game uninstall component signature could not be verified.");

                ct.ThrowIfCancellationRequested();
                process = Process.Start(new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    ArgumentList = { "-q" },
                });
            }
            using (process)
            {
                if (process is null) throw new InstallException("The game uninstall component could not be started.");
                // 开始后等待供应商组件退出，避免在进程仍访问文件时删除游戏内容。
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InstallException($"The game uninstall component returned {process.ExitCode}.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InstallException("The game uninstall component could not be started.", ex);
        }
    }

    private static GameUninstallInfo? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return JsonSerializer.Deserialize(value, GameUninstallJsonContext.Default.GameUninstallInfo); }
        catch (JsonException) { return null; }
    }
}

internal sealed record GameUninstallInfo(
    [property: JsonPropertyName("uninstall_path")] string? Path,
    [property: JsonPropertyName("uninstall_params")] string? Arguments);

[JsonSerializable(typeof(GameUninstallInfo))]
internal sealed partial class GameUninstallJsonContext : JsonSerializerContext;
