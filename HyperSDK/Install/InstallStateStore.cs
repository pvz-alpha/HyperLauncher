using System.Text.Json;

namespace HyperSDK.Install;

public sealed class InstallStateStore
{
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
            return await JsonSerializer
                .DeserializeAsync(stream, InstallJsonContext.Default.InstallStateDocument, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task SaveAsync(InstallStateDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, InstallJsonContext.Default.InstallStateDocument);
        await DurableFile.WriteAllBytesAtomicAsync(StateFile, bytes, ct).ConfigureAwait(false);
    }

    public void Delete() => DurableFile.TryDeleteDirectory(InstallPaths.StateDirectory(_installRoot));

    public InstallLock? TryAcquireLock()
    {
        var path = InstallPaths.LockFile(_installRoot);
        FileStream? handle = null;

        try
        {
            DurableFile.EnsureDirectory(InstallPaths.StateDirectory(_installRoot));
            handle = new FileStream(
                LongPath.Io(path), FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 64, FileOptions.DeleteOnClose);

            var stamp = DurableFile.Utf8NoBom.GetBytes(
                $"{Environment.ProcessId} {DateTimeOffset.UtcNow:O}\n");
            handle.Write(stamp);
            handle.Flush();

            return new InstallLock(handle);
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

    internal InstallLock(FileStream handle) => _handle = handle;

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, null);
        try { handle?.Dispose(); }
        catch (IOException) {   }
    }
}
