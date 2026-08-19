using System.Text.Json;

namespace HyperSDK.Install;

public sealed class InstallJournal : IAsyncDisposable
{
    private readonly string _installRoot;
    private readonly string _rollbackDirectory;
    private FileStream? _stream;
    private readonly List<JournalRecord> _records = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _backupCounter;
    private int _gateDisposed;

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

        var backup = existed ? NextBackupName() : null;

        await AppendAsync(new JournalRecord
        {
            Op = existed ? JournalOp.Replace : JournalOp.Place,
            Path = relativePath,
            Backup = backup,
        }, ct).ConfigureAwait(false);

        if (backup is not null)
            await DisplaceAsync(target, backup, ct).ConfigureAwait(false);

        return await DurableFile.ReplaceAsync(stagedFile, target, ct).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string relativePath, CancellationToken ct)
    {
        var target = Resolve(relativePath);
        if (!DurableFile.Exists(target)) return;

        var backup = NextBackupName();

        await AppendAsync(new JournalRecord
        {
            Op = JournalOp.Remove,
            Path = relativePath,
            Backup = backup,
        }, ct).ConfigureAwait(false);

        await DisplaceAsync(target, backup, ct).ConfigureAwait(false);
        DurableFile.PruneEmptyDirectories(Path.GetDirectoryName(target)!, _installRoot);
    }

    public static async Task<int> UnwindAsync(
        string installRoot, IReadOnlyList<JournalRecord> records, CancellationToken ct)
    {
        var result = await TryUnwindAsync(installRoot, records, ct).ConfigureAwait(false);
        return result.Undone;
    }

    internal static async Task<JournalUnwindResult> TryUnwindAsync(
        string installRoot, IReadOnlyList<JournalRecord> records, CancellationToken ct)
    {
        var root = LongPath.Full(installRoot);
        var rollback = InstallPaths.RollbackDirectory(root);
        var undone = 0;
        var complete = true;

        for (var i = records.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var record = records[i];

            if (!PathSafety.TryResolve(root, record.Path, out var target, out _, out _)) continue;

            switch (record.Op)
            {
                case JournalOp.Place:
                    if (DurableFile.TryDelete(target)) undone++;
                    if (!DurableFile.TryGetFilePresence(target, out var placedStillExists) || placedStillExists)
                    {
                        complete = false;
                        break;
                    }

                    DurableFile.PruneEmptyDirectories(Path.GetDirectoryName(target)!, root);
                    break;

                case JournalOp.Replace:
                case JournalOp.Remove:
                    if (record.Backup is null)
                    {
                        complete = false;
                        break;
                    }

                    var saved = Path.Combine(rollback, record.Backup);
                    if (!DurableFile.TryGetFilePresence(saved, out var backupExists))
                    {
                        complete = false;
                        break;
                    }

                    if (!backupExists)
                    {
                        if (!DurableFile.TryGetFilePresence(target, out var originalStillExists) ||
                            !originalStillExists)
                            complete = false;
                        break;
                    }

                    try
                    {
                        await DurableFile.ReplaceAsync(saved, target, ct).ConfigureAwait(false);
                        undone++;
                    }
                    catch (IOException) { complete = false; }
                    catch (UnauthorizedAccessException) { complete = false; }
                    break;

                case JournalOp.Mkdir:
                    DurableFile.PruneEmptyDirectories(target, root);
                    break;
            }
        }

        return new JournalUnwindResult(undone, complete);
    }

    public async ValueTask CommitAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        DurableFile.TryDelete(InstallPaths.JournalFile(_installRoot));
        DurableFile.TryDeleteDirectory(_rollbackDirectory);
    }

    private string NextBackupName() =>
        $"{Interlocked.Increment(ref _backupCounter):D6}.bak";

    private async Task DisplaceAsync(string target, string backup, CancellationToken ct)
    {
        var destination = Path.Combine(_rollbackDirectory, backup);
        DurableFile.EnsureDirectory(_rollbackDirectory);
        await DurableFile.ReplaceAsync(target, destination, ct).ConfigureAwait(false);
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
        var stream = Interlocked.Exchange(ref _stream, null);
        try
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.Exchange(ref _gateDisposed, 1) == 0) _gate.Dispose();
        }
    }
}

internal readonly record struct JournalUnwindResult(int Undone, bool IsComplete);
