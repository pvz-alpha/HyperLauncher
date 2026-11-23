using HyperSDK.Models;

namespace HyperSDK.Install;

public sealed class InstallStateStore
{
    private const int Format = 1;
    private readonly string _installRoot;

    public InstallStateStore(string installRoot)
    {
        _installRoot = LongPath.Full(installRoot);
        StateFile = InstallPaths.StateFile(_installRoot);
    }

    public string InstallRoot => _installRoot;

    public string StateFile { get; }

    public async Task<InstallStateDocument?> LoadAsync(CancellationToken ct = default)
    {
        if (!DurableFile.Exists(StateFile)) return null;

        try
        {
            await using var stream = DurableFile.OpenRead(StateFile);
            if (stream.Length is <= 0 or > 1024 * 1024) return null;
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            using var reader = new BinaryReader(new ReadOnlyMemoryStream(bytes));
            if (reader.ReadInt32() != Format) return null;
            return new InstallStateDocument
            {
                InstallRoot = _installRoot,
                AppCode = ReadText(reader),
                Version = ReadText(reader),
                Branch = ReadText(reader),
                InstalledAt = reader.ReadBoolean() ? ReadTime(reader) : null,
                FileCount = reader.ReadInt32(),
                TotalSize = reader.ReadInt64(),
                Pending = reader.ReadBoolean() ? new PendingOperation
                {
                    Operation = (InstallOperation)reader.ReadByte(),
                    TargetVersion = ReadText(reader),
                    FromVersion = ReadText(reader),
                    Phase = (DownloadPhase)reader.ReadByte(),
                    StartedAt = ReadTime(reader),
                    ProcessId = reader.ReadInt32(),
                    StagingDirectory = ReadText(reader),
                    OwnsRoot = reader.ReadBoolean(),
                    Journalled = reader.ReadBoolean(),
                } : null,
                LastResult = reader.ReadBoolean() ? new OperationOutcome
                {
                    Operation = (InstallOperation)reader.ReadByte(),
                    Status = (InstallStatus)reader.ReadByte(),
                    At = ReadTime(reader),
                    Version = ReadText(reader),
                    Error = ReadText(reader),
                } : null,
            };
        }
        catch (FormatException) { return null; }
        catch (ArgumentException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal async Task<InstallStateDocument?> LoadForOperationAsync(CancellationToken ct)
    {
        var state = await LoadAsync(ct).ConfigureAwait(false);
        if (state is null &&
            (!DurableFile.TryGetFilePresence(StateFile, out var exists) || exists ||
             !DurableFile.TryGetFilePresence(InstallPaths.JournalFile(_installRoot), out var journalExists) || journalExists))
            throw new InstallException("The transaction state is unreadable. The journal and backups were preserved.");
        return state;
    }

    public async Task SaveAsync(InstallStateDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);

        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(Format);
        writer.Write(document.AppCode ?? "");
        writer.Write(document.Version ?? "");
        writer.Write(document.Branch ?? "");
        writer.Write(document.InstalledAt.HasValue);
        if (document.InstalledAt is { } installedAt) WriteTime(writer, installedAt);
        writer.Write(document.FileCount);
        writer.Write(document.TotalSize);

        writer.Write(document.Pending is not null);
        if (document.Pending is { } pending)
        {
            writer.Write((byte)pending.Operation);
            writer.Write(pending.TargetVersion ?? "");
            writer.Write(pending.FromVersion ?? "");
            writer.Write((byte)pending.Phase);
            WriteTime(writer, pending.StartedAt);
            writer.Write(pending.ProcessId);
            writer.Write(pending.StagingDirectory ?? "");
            writer.Write(pending.OwnsRoot);
            writer.Write(pending.Journalled);
        }

        writer.Write(document.LastResult is not null);
        if (document.LastResult is { } result)
        {
            writer.Write((byte)result.Operation);
            writer.Write((byte)result.Status);
            WriteTime(writer, result.At);
            writer.Write(result.Version ?? "");
            writer.Write(result.Error ?? "");
        }

        await DurableFile.WriteAllBytesAtomicAsync(StateFile, bytes.GetBuffer().AsMemory(0, (int)bytes.Length), ct)
            .ConfigureAwait(false);
    }

    private static string? ReadText(BinaryReader reader) =>
        reader.ReadString() is { Length: > 0 } text ? text : null;

    private static DateTimeOffset ReadTime(BinaryReader reader) =>
        new(reader.ReadInt64(), TimeSpan.FromMinutes(reader.ReadInt16()));

    private static void WriteTime(BinaryWriter writer, DateTimeOffset at)
    {
        writer.Write(at.Ticks);
        writer.Write((short)at.Offset.TotalMinutes);
    }

    public void Delete()
    {
        var directory = InstallPaths.StateDirectory(_installRoot);
        if (!DurableFile.DirectoryExists(directory)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(LongPath.Io(directory)))
        {
            if (string.Equals(Path.GetFileName(entry), InstallPaths.LockFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (Directory.Exists(entry)) DurableFile.TryDeleteDirectory(entry);
            else DurableFile.TryDelete(entry);
        }
    }

    public InstallLock? TryAcquireLock()
    {
        var path = InstallPaths.LockFile(_installRoot);
        FileStream? handle = null;

        try
        {
            if (!PathSafety.TryResolve(_installRoot,
                    $"{InstallPaths.LauncherTemporaryDirectoryName}/{InstallPaths.StateDirectoryName}/{InstallPaths.LockFileName}",
                    out _, out _, out _))
                return null;
            if (DurableFile.Exists(path) && !OfficialStaging.IsPlain(path, 0)) return null;
            DurableFile.EnsureDirectory(InstallPaths.StateDirectory(_installRoot));
            handle = new FileStream(
                LongPath.Io(path), FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 64, FileOptions.DeleteOnClose);

            var stamp = DurableFile.Utf8NoBom.GetBytes(
                $"{Environment.ProcessId} {DateTimeOffset.UtcNow:O}\n");
            handle.Write(stamp);
            handle.Flush();

            return new InstallLock(handle, _installRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            handle?.Dispose();
            return null;
        }
    }
}

public sealed class InstallLock : IDisposable
{
    private FileStream? _handle;
    private readonly string _root;

    internal InstallLock(FileStream handle, string root)
    {
        _handle = handle;
        _root = root;
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, null);
        if (handle is null) return;
        try { handle.Dispose(); }
        catch (IOException) { }
        DurableFile.PruneEmptyDirectories(InstallPaths.StateDirectory(_root), _root);
    }
}
