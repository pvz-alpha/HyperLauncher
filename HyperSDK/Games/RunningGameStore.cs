using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Install;

namespace HyperSDK.Games;

public sealed record RunningGameRecord
{
    [JsonPropertyName("appcode")] public string AppCode { get; init; } = "";

    [JsonPropertyName("pid")] public int ProcessId { get; init; }

    // 同时校验进程创建时间，避免 PID 重用后误关联。
    [JsonPropertyName("started_at")] public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("executable")] public string? ExecutablePath { get; init; }

    [JsonPropertyName("command_line")] public string? CommandLine { get; init; }

    [JsonPropertyName("elevated")] public bool Elevated { get; init; }
}

public sealed record RunningGamesDocument
{
    public const int CurrentSchema = 1;

    [JsonPropertyName("schema")] public int Schema { get; init; } = CurrentSchema;

    [JsonPropertyName("games")] public IReadOnlyList<RunningGameRecord> Games { get; init; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true)]
[JsonSerializable(typeof(RunningGamesDocument))]
internal sealed partial class GamesJsonContext : JsonSerializerContext;

public sealed class RunningGameStore
{
    public const string FileName = "running-games.json";

    // 同一路径共用一把锁，防止多个实例交错覆盖状态。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FileGate> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    private static long _tickets;

    private readonly string? _path;

    public RunningGameStore(string? dataDirectory)
    {
        _path = string.IsNullOrWhiteSpace(dataDirectory)
            ? null
            : Path.Combine(LongPath.Full(dataDirectory), FileName);
    }

    public string? FilePath => _path;

    public async Task<IReadOnlyList<RunningGameRecord>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_path is null || !DurableFile.Exists(_path)) return [];

        try
        {
            await using var stream = DurableFile.OpenRead(_path);
            var document = await JsonSerializer
                .DeserializeAsync(stream, GamesJsonContext.Default.RunningGamesDocument, cancellationToken)
                .ConfigureAwait(false);

            return document?.Games ?? [];
        }
        catch (JsonException) { return []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public void ScheduleSave(Func<IReadOnlyList<RunningGameRecord>> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_path is null) return;

        var ticket = Interlocked.Increment(ref _tickets);

        // 获取文件锁后再取快照，保证写入的是最新状态。
        _ = Task.Run(async () =>
        {
            try
            {
                await WriteTicketedAsync(ticket, snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }, CancellationToken.None);
    }

    public async Task SaveAsync(
        IReadOnlyList<RunningGameRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (_path is null) return;

        var ticket = Interlocked.Increment(ref _tickets);
        await WriteTicketedAsync(ticket, () => records, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteTicketedAsync(
        long ticket, Func<IReadOnlyList<RunningGameRecord>> snapshot, CancellationToken cancellationToken)
    {
        if (_path is null) return;

        var gate = Gates.GetOrAdd(_path, static _ => new FileGate());

        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (gate.LastWritten > ticket) return;

            await WriteAsync(ticket, snapshot(), cancellationToken).ConfigureAwait(false);
            gate.LastWritten = ticket;
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    private async Task WriteAsync(long ticket, IReadOnlyList<RunningGameRecord> records, CancellationToken cancellationToken)
    {
        if (_path is null) return;

        DurableFile.EnsureDirectory(Path.GetDirectoryName(_path));

        var document = new RunningGamesDocument { Games = records };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, GamesJsonContext.Default.RunningGamesDocument);

        // 先写临时文件再原子替换，避免断电留下半份状态。
        var staged = $"{_path}.{Environment.ProcessId:x}.{ticket:x}.hltmp";
        try
        {
            await using (var stream = DurableFile.CreateWrite(staged))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(LongPath.Ext(staged), LongPath.Ext(_path), overwrite: true);
        }
        catch
        {
            DurableFile.TryDelete(staged);
            throw;
        }
    }

    private sealed class FileGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);

        // 仅在持有 Semaphore 时访问。
        public long LastWritten;
    }
}
