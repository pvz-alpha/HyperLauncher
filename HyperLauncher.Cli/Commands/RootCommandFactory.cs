using System.CommandLine;
using System.CommandLine.Invocation;
using HyperLauncher.Cli.Composition;
using HyperLauncher.Cli.Execution;
using HyperSDK.Abstractions;
using HyperSDK.Install;
using HyperSDK.Models;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Cli.Commands;

public static class RootCommandFactory
{
    private static readonly Option<string?> LogOption = new("--log", "追加写入 CLI 诊断日志的路径");
    public static RootCommand Create()
    {
        var json = new Option<bool>("--json", "输出最终 JSON");
        var quiet = new Option<bool>("--quiet", "只输出最终结果和错误");
        var timeout = new Option<int?>("--timeout", "操作超时时间（秒）");
        var root = new RootCommand("HyperLauncher 无界面命令行");
        root.AddGlobalOption(json); root.AddGlobalOption(quiet); root.AddGlobalOption(timeout); root.AddGlobalOption(LogOption);
        root.AddCommand(ListCommand(json, quiet, timeout));
        root.AddCommand(LaunchCommand(json, quiet, timeout));
        root.AddCommand(ActionCommand("install", false, json, quiet, timeout));
        root.AddCommand(ActionCommand("update", true, json, quiet, timeout));
        root.AddCommand(PreDownloadCommand(json, quiet, timeout));
        root.AddCommand(VerifyCommand(false, json, quiet, timeout));
        root.AddCommand(VerifyCommand(true, json, quiet, timeout));
        root.AddCommand(ChannelCommand(json, quiet, timeout));
        return root;
    }

    private static Command ListCommand(Option<bool> json, Option<bool> quiet, Option<int?> timeout)
    {
        var command = new Command("list", "列出游戏和已探测安装");
        command.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) =>
        { await op.InitializeAsync(ct); var games = op.List(); return output.Result(new CliListResult(games), string.Join(Environment.NewLine, games.Select(g => $"{g.AppCode}\t{g.Name}\t{g.ActivePath ?? "-"}\t{g.Version ?? "-"}"))); }));
        return command;
    }

    private static Command LaunchCommand(Option<bool> json, Option<bool> quiet, Option<int?> timeout)
    {
        var command = new Command("launch", "启动已安装游戏");
        var game = new Option<string>("--game") { IsRequired = true };
        var path = new Option<string?>("--path"); var channel = new Option<string?>("--channel");
        var noInjection = new Option<bool>("--no-injection"); var injection = new Option<string?>("--injection");
        var dll = new Option<string[]>("--dll") { AllowMultipleArgumentsPerToken = false };
        command.AddOption(game); command.AddOption(path); command.AddOption(channel); command.AddOption(noInjection); command.AddOption(injection); command.AddOption(dll);
        command.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) =>
        {
            var methodText = c.ParseResult.GetValueForOption(injection);
            var method = methodText?.ToLowerInvariant() switch { null => (InjectionMethod?)null, "remote-thread" => InjectionMethod.RemoteThread, "thread-context" => InjectionMethod.ThreadContext, _ => throw new ArgumentException("--injection must be remote-thread or thread-context") };
            var result = await op.LaunchAsync(c.ParseResult.GetValueForOption(game)!, c.ParseResult.GetValueForOption(path), c.ParseResult.GetValueForOption(channel), c.ParseResult.GetValueForOption(noInjection), method, c.ParseResult.GetValueForOption(dll) ?? [], ct);
            if (!result.Started) throw new InvalidOperationException(result.Error ?? "Game did not start.");
            return output.Result(new CliLaunchResult(result.Started, result.ProcessId, result.CommandLine), $"started {result.ProcessId}");
        }));
        return command;
    }

    private static Command ActionCommand(string name, bool update, Option<bool> json, Option<bool> quiet, Option<int?> timeout)
    {
        var command = new Command(name, update ? "执行正式更新" : "安装游戏");
        var game = new Option<string>("--game") { IsRequired = true }; var path = new Option<string?>("--path"); var channel = new Option<string?>("--channel");
        command.AddOption(game); command.AddOption(path); command.AddOption(channel);
        command.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) =>
        {
            if (c.ParseResult.GetValueForOption(path) is not null || c.ParseResult.GetValueForOption(channel) is not null)
                throw new ArgumentException("--path/--channel are not supported by the current installer coordinator; register or select the installation first.");
            var code = await op.RunActionAsync(c.ParseResult.GetValueForOption(game)!, update, ct);
            return code == 0 ? output.Result(new CliStatusResult(name, "completed"), $"{name} completed") : output.Error($"{name} failed", (CliExitCode)code);
        }));
        return command;
    }

    private static Command PreDownloadCommand(Option<bool> json, Option<bool> quiet, Option<int?> timeout)
    {
        var command = new Command("predownload", "下载并校验预下载分卷"); var game = new Option<string>("--game") { IsRequired = true }; command.AddOption(game);
        command.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) => { var code = await op.RunPreDownloadAsync(c.ParseResult.GetValueForOption(game)!, ct); return code == 0 ? output.Result(new CliStatusResult("predownload", "completed"), "predownload completed") : output.Error("predownload failed", (CliExitCode)code); }));
        return command;
    }

    private static Command VerifyCommand(bool repair, Option<bool> json, Option<bool> quiet, Option<int?> timeout)
    {
        var name = repair ? "repair" : "verify"; var command = new Command(name, repair ? "修复完整性问题" : "检查游戏完整性"); var game = new Option<string>("--game") { IsRequired = true }; command.AddOption(game);
        command.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) =>
        {
            var report = await op.VerifyAsync(c.ParseResult.GetValueForOption(game)!, new CliProgressRenderer(output), ct);
            if (repair && !report.IsHealthy) await op.RepairAsync(report.AppCode, report, new CliProgressRenderer(output), ct);
            var text = $"checked {report.FilesChecked}; missing={report.Missing.Count}; corrupt={report.Corrupt.Count}";
            return report.IsHealthy || repair ? output.Result(report, text) : output.Error(text, CliExitCode.Integrity);
        }));
        return command;
    }

    private static Command ChannelCommand(Option<bool> json, Option<bool> quiet, Option<int?> timeout)
    {
        var command = new Command("channel", "管理游戏渠道");
        var list = new Command("list", "列出支持渠道"); var game = new Option<string>("--game") { IsRequired = true }; list.AddOption(game);
        list.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) => { var result = await op.ChannelsAsync(c.ParseResult.GetValueForOption(game)!, ct); return output.Result(result, $"{result.AppCode}: current={result.Current ?? "-"}; available={string.Join(",", result.Available)}"); }));
        var select = new Command("select", "选择已安装渠道"); var selectGame = new Option<string>("--game") { IsRequired = true }; var selectChannel = new Option<string>("--channel") { IsRequired = true }; select.AddOption(selectGame); select.AddOption(selectChannel);
        select.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) => { await op.SelectChannelAsync(c.ParseResult.GetValueForOption(selectGame)!, c.ParseResult.GetValueForOption(selectChannel)!, ct); return output.Result(new CliStatusResult("channel select", "selected"), "channel selected"); }));
        var convert = new Command("convert", "转换渠道文件"); var convertGame = new Option<string>("--game") { IsRequired = true }; var convertChannel = new Option<string>("--channel") { IsRequired = true }; var yes = new Option<bool>("--yes"); var dry = new Option<bool>("--dry-run"); convert.AddOption(convertGame); convert.AddOption(convertChannel); convert.AddOption(yes); convert.AddOption(dry);
        convert.SetHandler(async (InvocationContext c) => await Run(c, json, quiet, timeout, async (op, output, ct) => { await op.ConvertChannelAsync(c.ParseResult.GetValueForOption(convertGame)!, c.ParseResult.GetValueForOption(convertChannel)!, c.ParseResult.GetValueForOption(dry), c.ParseResult.GetValueForOption(yes), output, ct); return output.Result(new CliStatusResult("channel convert", c.ParseResult.GetValueForOption(dry) ? "planned" : "completed"), "channel conversion completed"); }));
        command.AddCommand(list); command.AddCommand(select); command.AddCommand(convert); return command;
    }

    private static async Task Run(InvocationContext context, Option<bool> json, Option<bool> quiet, Option<int?> timeout, Func<CliOperationService, CliOutput, CancellationToken, Task<int>> action)
    {
        var output = new CliOutput(context.ParseResult.GetValueForOption(json), context.ParseResult.GetValueForOption(quiet));
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var seconds = context.ParseResult.GetValueForOption(timeout); if (seconds is > 0) cancellation.CancelAfter(TimeSpan.FromSeconds(seconds.Value));
        try
        {
            await using var host = CliHost.Build(CliBootstrap.Create());
            var operation = host.GetRequiredService<CliOperationService>();
            await operation.InitializeAsync(cancellation.Token).ConfigureAwait(false);
            context.ExitCode = await action(operation, output, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { context.ExitCode = output.Error("Operation cancelled or timed out.", CliExitCode.Cancelled); }
        catch (KeyNotFoundException ex) { context.ExitCode = output.Error(ex.Message, CliExitCode.NotFound); }
        catch (UnauthorizedAccessException ex) { context.ExitCode = output.Error(ex.Message, CliExitCode.Permission); }
        catch (InstallLockedException ex) { context.ExitCode = output.Error(ex.Message, CliExitCode.Busy); }
        catch (HttpRequestException ex) { context.ExitCode = output.Error(ex.Message, CliExitCode.Network); }
        catch (ArgumentException ex) { context.ExitCode = output.Error(ex.Message, CliExitCode.InvalidArguments); }
        catch (Exception ex) { WriteLog(context, ex); context.ExitCode = output.Error(ex.Message, CliExitCode.Internal); }
    }

    private static void WriteLog(InvocationContext context, Exception exception)
    {
        var path = context.ParseResult.GetValueForOption(LogOption);
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.AppendAllText(full, $"[{DateTimeOffset.Now:O}] {exception.GetType().Name}: {exception.Message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
