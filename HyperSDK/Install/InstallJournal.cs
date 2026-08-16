using System.Text.Json;

namespace HyperSDK.Install;

public sealed class InstallJournal : IAsyncDisposable
{
    private readonly string _installRoot;
    private readonly string _rollbackDirectory;
    private readonly FileStream? _stream;
    private readonly List<JournalRecord> _records = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _backupCounter;

    private InstallJournal(string installRoot, FileStream? stream)
    {
        _installRoot = installRoot;
        _rollbackDirectory = InstallPaths.RollbackDirectory(installRoot);
        _stream = stream;
    }

    public bool IsPersistent => _stream is not null;

    public IReadOnlyList<JournalRecord> Records => _records;

    public static InstallJournal Create(string installRoot)
    {
        var root = LongPath.Full(installRoot);
        var path = InstallPaths.JournalFile(root);
        DurableFile.EnsureDirectory(InstallPaths.StateDirectory(root));
        DurableFile.TryDeleteDirectory(InstallPaths.RollbackDirectory(root));

        var stream = new FileStream(
            LongPath.Io(path), FileMode.Create, FileAccess.Write, FileShare.Read,
            bufferSize: 4096, FileOptions.WriteThrough);

        return new InstallJournal(root, stream);
    }

    public static InstallJournal InMemory(string installRoot) => new(LongPath.Full(installRoot), null);

    public static async Task<IReadOnlyList<JournalRecord>> ReadAsync(string installRoot, CancellationToken ct)
    {
        var path = InstallPaths.JournalFile(LongPath.Full(installRoot));
        if (!DurableFile.Exists(path)) return [];

        var records = new List<JournalRecord>();
        using var reader = new StreamReader(
            new FileStream(LongPath.Io(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 64 * 1024, FileOptions.Asynchronous),
            DurableFile.Utf8NoBom);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            try
            {
                var record = JsonSerializer.Deserialize(line, InstallJournalJsonContext.Default.JournalRecord);
                if (record is not null) records.Add(record);
            }
            catch (JsonException)
            {

            }
        }

        return records;
    }

    public async Task<bool> PlaceAsync(string relativePath, string stagedFile, CancellationToken ct)
    {
        var target = Resolve(relativePath);
        var existed = DurableFile.Exists(target);

        string? backup = null;
        if (existed) backup = await DisplaceAsync(target, ct).ConfigureAwait(false);

        await AppendAsync(new JournalRecord
        {
            Op = existed ? JournalOp.Replace : JournalOp.Place,
            Path = relativePath,
            Backup = backup,
        }, ct).ConfigureAwait(false);

        return await DurableFile.ReplaceAsync(stagedFile, target, ct).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string relativePath, CancellationToken ct)
    {
        var target = Resolve(relativePath);
        if (!DurableFile.Exists(target)) return;

        var backup = await DisplaceAsync(target, ct).ConfigureAwait(false);

        await AppendAsync(new JournalRecord
        {
            Op = JournalOp.Remove,
            Path = relativePath,
            Backup = backup,
        }, ct).ConfigureAwait(false);

        DurableFile.PruneEmptyDirectories(Path.GetDirectoryName(target)!, _installRoot);
    }

    public static async Task<int> UnwindAsync(
        string installRoot, IReadOnlyList<JournalRecord> records, CancellationToken ct)
    {
        var root = LongPath.Full(installRoot);
        var rollback = InstallPaths.RollbackDirectory(root);
        var undone = 0;

        for (var i = records.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var record = records[i];

            if (!PathSafety.TryResolve(root, record.Path, out var target, out _, out _)) continue;

            switch (record.Op)
            {
                case JournalOp.Place:
                    if (DurableFile.TryDelete(target)) undone++;
                    DurableFile.PruneEmptyDirectories(Path.GetDirectoryName(target)!, root);
                    break;

                case JournalOp.Replace:
                case JournalOp.Remove:
                    if (record.Backup is null) break;
                    var saved = Path.Combine(rollback, record.Backup);
                    if (!DurableFile.Exists(saved)) break;
                    try
                    {
                        await DurableFile.ReplaceAsync(saved, target, ct).ConfigureAwait(false);
                        undone++;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    break;

                case JournalOp.Mkdir:
                    DurableFile.PruneEmptyDirectories(target, root);
                    break;
            }
        }

        return undone;
    }

    public async ValueTask CommitAsync()
    {
        await DisposeAsync().ConfigureAwait(false);
        DurableFile.TryDelete(InstallPaths.JournalFile(_installRoot));
        DurableFile.TryDeleteDirectory(_rollbackDirectory);
    }

    private async Task<string> DisplaceAsync(string target, CancellationToken ct)
    {
        var name = $"{Interlocked.Increment(ref _backupCounter):D6}.bak";
        var destination = Path.Combine(_rollbackDirectory, name);
        DurableFile.EnsureDirectory(_rollbackDirectory);
        await DurableFile.ReplaceAsync(target, destination, ct).ConfigureAwait(false);
        return name;
    }

    private async Task AppendAsync(JournalRecord record, CancellationToken ct)
    {
        _records.Add(record);
        if (_stream is null) return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var line = JsonSerializer.Serialize(record, InstallJournalJsonContext.Default.JournalRecord);
            var bytes = DurableFile.Utf8NoBom.GetBytes(line + "\n");
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string Resolve(string relativePath)
    {
        if (!PathSafety.TryResolve(_installRoot, relativePath, out var full, out _, out var reason))
            throw new InstallException($"Refusing to touch '{relativePath}' outside the install root ({reason}).");
        return full;
    }

    public async ValueTask DisposeAsync()
    {
        if (_stream is not null) await _stream.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
