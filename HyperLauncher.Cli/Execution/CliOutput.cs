using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Abstractions;

namespace HyperLauncher.Cli.Execution;

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(CliListResult))]
[JsonSerializable(typeof(CliGameResult))]
[JsonSerializable(typeof(CliInstallationResult))]
[JsonSerializable(typeof(CliChannelResult))]
[JsonSerializable(typeof(CliLaunchResult))]
[JsonSerializable(typeof(CliStatusResult))]
[JsonSerializable(typeof(IntegrityReport))]
[JsonSerializable(typeof(string))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

public sealed record CliListResult(IReadOnlyList<CliGameResult> Games);
public sealed record CliGameResult(string AppCode, string? Name, string? ActivePath, string? Version, IReadOnlyList<CliInstallationResult> Installations);
public sealed record CliInstallationResult(string Path, string? Version, string? Channel, string? ChannelId);
public sealed record CliChannelResult(string AppCode, string? Current, IReadOnlyList<string> Available, IReadOnlyList<ChannelDifferenceResult>? Differences = null);
public sealed record ChannelDifferenceResult(string Path, string Action, long Size, long TransferSize);
public sealed record CliLaunchResult(bool Started, int? ProcessId, string? CommandLine);
public sealed record CliStatusResult(string Operation, string Status);

public union CliCommandResult(
    CliListResult,
    CliGameResult,
    CliChannelResult,
    CliLaunchResult,
    CliStatusResult,
    IntegrityReport);

public sealed class CliOutput
{
    private readonly bool _json;
    private readonly bool _quiet;
    public CliOutput(bool json, bool quiet) { _json = json; _quiet = quiet; }
    public void Progress(string message) { if (!_quiet) Console.Error.WriteLine(message); }
    public int Result(CliCommandResult result, string? text = null)
    {
        if (_json)
        {
            var payload = result switch
            {
                CliListResult value => JsonSerializer.Serialize(value, CliJsonContext.Default.CliListResult),
                CliGameResult value => JsonSerializer.Serialize(value, CliJsonContext.Default.CliGameResult),
                CliChannelResult value => JsonSerializer.Serialize(value, CliJsonContext.Default.CliChannelResult),
                CliLaunchResult value => JsonSerializer.Serialize(value, CliJsonContext.Default.CliLaunchResult),
                CliStatusResult value => JsonSerializer.Serialize(value, CliJsonContext.Default.CliStatusResult),
                IntegrityReport value => JsonSerializer.Serialize(value, CliJsonContext.Default.IntegrityReport),
            };
            Console.Out.WriteLine($"{{\"success\":true,\"result\":{payload},\"error\":null,\"code\":0}}");
        }
        else if (!string.IsNullOrWhiteSpace(text)) Console.Out.WriteLine(text);
        return 0;
    }
    public int Error(string message, CliExitCode code)
    {
        if (_json) Console.Out.WriteLine($"{{\"success\":false,\"result\":null,\"error\":{JsonSerializer.Serialize(message, CliJsonContext.Default.String)},\"code\":{(int)code}}}");
        else Console.Error.WriteLine(message);
        return (int)code;
    }
}
