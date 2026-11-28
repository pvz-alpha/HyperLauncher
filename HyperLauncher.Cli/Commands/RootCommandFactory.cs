using System.CommandLine;
using HyperLauncher.Cli.Composition;
using HyperLauncher.Cli.Execution;
using HyperSDK.Abstractions;
using HyperSDK.Install;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Cli.Commands;

public static class RootCommandFactory
{
    public static RootCommand Create() => new Commands().CreateRoot();

    private sealed class Commands
    {
        private readonly Option<bool> _json = new("--json") { Description = "输出最终 JSON", Recursive = true };
        private readonly Option<bool> _quiet = new("--quiet") { Description = "只输出最终结果和错误", Recursive = true };
        private readonly Option<int?> _timeout = new("--timeout") { Description = "操作超时时间（秒）", Recursive = true };
        private readonly Option<string?> _log = new("--log") { Description = "追加写入 CLI 诊断日志的路径", Recursive = true };

        public RootCommand CreateRoot() =>
        [
            with("HyperLauncher 无界面命令行"),
            _json, _quiet, _timeout, _log,
            ListCommand(),
            LaunchCommand(),
            ActionCommand("install", update: false),
            ActionCommand("update", update: true),
            PreDownloadCommand(),
            VerifyCommand(repair: false),
            VerifyCommand(repair: true),
            ChannelCommand(),
        ];

        private Command ListCommand()
        {
            var command = new Command("list", "列出游戏和已探测安装");
            command.SetAction((parsed, invocationToken) => RunAsync(parsed, (operations, output, _) =>
            {
                var games = operations.List();
                var text = string.Join(Environment.NewLine, games.Select(game =>
                    $"{game.AppCode}\t{game.Name}\t{game.ActivePath ?? "-"}\t{game.Version ?? "-"}"));
                return Task.FromResult(output.Result(new CliListResult(games), text));
            }, invocationToken));
            return command;
        }

        private Command LaunchCommand()
        {
            var game = new Option<string>("--game") { Required = true };
            var path = new Option<string?>("--path");
            var channel = new Option<string?>("--channel");
            var noInjection = new Option<bool>("--no-injection");
            var injection = new Option<string?>("--injection");
            var dll = new Option<string[]>("--dll") { AllowMultipleArgumentsPerToken = false };
            var command = new Command("launch", "启动已安装游戏") { game, path, channel, noInjection, injection, dll };
            command.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                var method = parsed.GetValue(injection)?.ToLowerInvariant() switch
                {
                    null => (InjectionMethod?)null,
                    "remote-thread" => InjectionMethod.RemoteThread,
                    "thread-context" => InjectionMethod.ThreadContext,
                    _ => throw new ArgumentException("--injection must be remote-thread or thread-context"),
                };
                var result = await operations.LaunchAsync(
                    parsed.GetValue(game)!, parsed.GetValue(path), parsed.GetValue(channel),
                    parsed.GetValue(noInjection), method, parsed.GetValue(dll) ?? [], cancellationToken).ConfigureAwait(false);
                if (!result.Started)
                    throw new InvalidOperationException(result.Error ?? "Game did not start.");

                return output.Result(new CliLaunchResult(result.Started, result.ProcessId, result.CommandLine),
                    $"started {result.ProcessId}");
            }, invocationToken));
            return command;
        }

        private Command ActionCommand(string name, bool update)
        {
            var game = new Option<string>("--game") { Required = true };
            var path = new Option<string?>("--path");
            var channel = new Option<string?>("--channel");
            var command = new Command(name, update ? "执行正式更新" : "安装游戏") { game, path, channel };
            command.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                if (parsed.GetValue(path) is not null || parsed.GetValue(channel) is not null)
                    throw new ArgumentException("--path/--channel are not supported by the current installer coordinator; register or select the installation first.");

                var code = await operations.RunActionAsync(parsed.GetValue(game)!, update, cancellationToken).ConfigureAwait(false);
                return code == 0
                    ? output.Result(new CliStatusResult(name, "completed"), $"{name} completed")
                    : output.Error($"{name} failed", (CliExitCode)code);
            }, invocationToken));
            return command;
        }

        private Command PreDownloadCommand()
        {
            var game = new Option<string>("--game") { Required = true };
            var command = new Command("predownload", "下载并校验预下载分卷") { game };
            command.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                var code = await operations.RunPreDownloadAsync(parsed.GetValue(game)!, cancellationToken).ConfigureAwait(false);
                return code == 0
                    ? output.Result(new CliStatusResult("predownload", "completed"), "predownload completed")
                    : output.Error("predownload failed", (CliExitCode)code);
            }, invocationToken));
            return command;
        }

        private Command VerifyCommand(bool repair)
        {
            var name = repair ? "repair" : "verify";
            var game = new Option<string>("--game") { Required = true };
            var command = new Command(name, repair ? "修复完整性问题" : "检查游戏完整性") { game };
            command.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                var progress = new CliProgressRenderer(output);
                var report = await operations.VerifyAsync(parsed.GetValue(game)!, progress, cancellationToken).ConfigureAwait(false);
                if (repair && !report.IsHealthy)
                    await operations.RepairAsync(report.AppCode, report, progress, cancellationToken).ConfigureAwait(false);

                var text = $"checked {report.FilesChecked}; missing={report.Missing.Count}; corrupt={report.Corrupt.Count}";
                return report.IsHealthy || repair ? output.Result(report, text) : output.Error(text, CliExitCode.Integrity);
            }, invocationToken));
            return command;
        }

        private Command ChannelCommand()
        {
            var listGame = new Option<string>("--game") { Required = true };
            var list = new Command("list", "列出支持渠道") { listGame };
            list.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                var result = await operations.ChannelsAsync(parsed.GetValue(listGame)!, cancellationToken).ConfigureAwait(false);
                return output.Result(result,
                    $"{result.AppCode}: current={result.Current ?? "-"}; available={string.Join(",", result.Available)}");
            }, invocationToken));

            var selectGame = new Option<string>("--game") { Required = true };
            var selectChannel = new Option<string>("--channel") { Required = true };
            var select = new Command("select", "选择已安装渠道") { selectGame, selectChannel };
            select.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                await operations.SelectChannelAsync(parsed.GetValue(selectGame)!, parsed.GetValue(selectChannel)!, cancellationToken)
                    .ConfigureAwait(false);
                return output.Result(new CliStatusResult("channel select", "selected"), "channel selected");
            }, invocationToken));

            var convertGame = new Option<string>("--game") { Required = true };
            var convertChannel = new Option<string>("--channel") { Required = true };
            var yes = new Option<bool>("--yes");
            var dryRun = new Option<bool>("--dry-run");
            var convert = new Command("convert", "转换渠道文件") { convertGame, convertChannel, yes, dryRun };
            convert.SetAction((parsed, invocationToken) => RunAsync(parsed, async (operations, output, cancellationToken) =>
            {
                var planOnly = parsed.GetValue(dryRun);
                await operations.ConvertChannelAsync(parsed.GetValue(convertGame)!, parsed.GetValue(convertChannel)!,
                    planOnly, parsed.GetValue(yes), output, cancellationToken).ConfigureAwait(false);
                return output.Result(new CliStatusResult("channel convert", planOnly ? "planned" : "completed"),
                    planOnly ? "channel conversion planned" : "channel conversion completed");
            }, invocationToken));

            return new Command("channel", "管理游戏渠道") { list, select, convert };
        }

        private async Task<int> RunAsync(
            ParseResult parsed,
            Func<CliOperationService, CliOutput, CancellationToken, Task<int>> action,
            CancellationToken invocationToken)
        {
            var output = new CliOutput(parsed.GetValue(_json), parsed.GetValue(_quiet));
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(invocationToken);
            var seconds = parsed.GetValue(_timeout);
            if (seconds is > 0)
                cancellation.CancelAfter(TimeSpan.FromSeconds(seconds.Value));

            void CancelOperation(object? sender, ConsoleCancelEventArgs args)
            {
                args.Cancel = true;
                cancellation.Cancel();
            }

            Console.CancelKeyPress += CancelOperation;
            try
            {
                await using var host = CliHost.Build(CliBootstrap.Create());
                var operations = host.GetRequiredService<CliOperationService>();
                await operations.InitializeAsync(cancellation.Token).ConfigureAwait(false);
                return await action(operations, output, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return output.Error("Operation cancelled or timed out.", CliExitCode.Cancelled); }
            catch (KeyNotFoundException ex) { return output.Error(ex.Message, CliExitCode.NotFound); }
            catch (UnauthorizedAccessException ex) { return output.Error(ex.Message, CliExitCode.Permission); }
            catch (InstallLockedException ex) { return output.Error(ex.Message, CliExitCode.Busy); }
            catch (HttpRequestException ex) { return output.Error(ex.Message, CliExitCode.Network); }
            catch (ArgumentException ex) { return output.Error(ex.Message, CliExitCode.InvalidArguments); }
            catch (Exception ex)
            {
                WriteLog(parsed.GetValue(_log), ex);
                return output.Error(ex.Message, CliExitCode.Internal);
            }
            finally
            {
                Console.CancelKeyPress -= CancelOperation;
            }
        }

        private static void WriteLog(string? path, Exception exception)
        {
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
}
