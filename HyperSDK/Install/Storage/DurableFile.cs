using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace HyperSDK.Install;

public static class DurableFile
{

    private const int ErrorNotSameDevice = 0x11;

    internal const int CopyBufferSize = 2 * 1024 * 1024;

    internal const int HashBufferSize = 1024 * 1024;

    private static long _temporarySequence;

    public static async Task<bool> ReplaceAsync(string source, string destination, CancellationToken ct)
    {
        var src = LongPath.Full(source);
        var dst = LongPath.Full(destination);
        EnsureDirectory(Path.GetDirectoryName(dst));

        try
        {
            File.Move(LongPath.Ext(src), LongPath.Ext(dst), overwrite: true);
            return true;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorNotSameDevice)
        {
            await CrossVolumeReplaceAsync(src, dst, ct).ConfigureAwait(false);
            return false;
        }
    }

    private static async Task CrossVolumeReplaceAsync(string src, string dst, CancellationToken ct)
    {
        var staged = TemporaryPath(dst, ".hltmp");
        try
        {
            await CopyAsync(src, staged, null, ct).ConfigureAwait(false);
            File.Move(LongPath.Ext(staged), LongPath.Ext(dst), overwrite: true);
        }
        catch
        {
            TryDelete(staged);
            throw;
        }

        TryDelete(src);
    }

    public static async Task CopyAsync(
        string source, string destination, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        EnsureDirectory(Path.GetDirectoryName(LongPath.Full(destination)));

        await using var input = OpenRead(source);
        await using var output = new FileStream(
            LongPath.Io(destination), FileMode.Create, FileAccess.Write, FileShare.None,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                bytesDelta?.Report(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        output.Flush(flushToDisk: true);
    }

    public static async Task WriteAllBytesAtomicAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var full = LongPath.Full(path);
        EnsureDirectory(Path.GetDirectoryName(full));
        var temp = TemporaryPath(full, ".tmp");

        try
        {
            await using (var stream = new FileStream(
                LongPath.Ext(temp), FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(content, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(LongPath.Ext(temp), LongPath.Ext(full), overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static async Task<string?> TryComputeMd5Async(
        string path, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        try
        {
            return await ComputeMd5Async(path, bytesDelta, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task<string> ComputeMd5Async(
        string path, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        await using var stream = OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, HashBufferSize), ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                bytesDelta?.Report(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        Span<byte> digest = stackalloc byte[16];
        hash.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    public static FileStream OpenRead(string path) => new(
        LongPath.Io(path), FileMode.Open, FileAccess.Read, FileShare.Read,
        CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static FileStream CreateWrite(string path)
    {
        EnsureDirectory(Path.GetDirectoryName(LongPath.Full(path)));
        return new FileStream(
            LongPath.Io(path), FileMode.Create, FileAccess.Write, FileShare.None,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public static void EnsureDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(LongPath.Io(directory));
    }

    public static bool Exists(string path) => File.Exists(LongPath.Io(path));

    internal static bool TryGetFilePresence(string path, out bool exists)
    {
        try
        {
            _ = File.GetAttributes(LongPath.Io(path));
            exists = true;
            return true;
        }
        catch (FileNotFoundException)
        {
            exists = false;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            exists = false;
            return true;
        }
        catch (IOException)
        {
            exists = false;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            exists = false;
            return false;
        }
    }

    public static bool DirectoryExists(string path) => Directory.Exists(LongPath.Io(path));

    public static long LengthOf(string path)
    {
        try
        {
            var info = new FileInfo(LongPath.Io(path));
            return info.Exists ? info.Length : -1;
        }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }

    public static bool TryDelete(string path)
    {
        var io = LongPath.Io(path);
        try
        {
            if (!File.Exists(io)) return false;

            var attributes = File.GetAttributes(io);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(io, attributes & ~FileAttributes.ReadOnly);

            File.Delete(io);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool TryDeleteDirectory(string path)
    {
        try
        {
            var io = LongPath.Io(path);
            if (!Directory.Exists(io)) return false;
            Directory.Delete(io, recursive: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void PruneEmptyDirectories(string directory, string stopAt)
    {
        var stop = LongPath.Full(stopAt);
        var prefix = Path.EndsInDirectorySeparator(stop) ? stop : stop + Path.DirectorySeparatorChar;
        var current = LongPath.Full(directory);

        while (current.Length > prefix.Length && current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var io = LongPath.Ext(current);
                if (Directory.Exists(io))
                {
                    if (Directory.EnumerateFileSystemEntries(io).Any()) return;
                    Directory.Delete(io);
                }
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            var parent = Path.GetDirectoryName(current);
            if (parent is null) return;
            current = parent;
        }
    }

    private static string TemporaryPath(string path, string extension) =>
        $"{path}.{Environment.ProcessId:x}.{Interlocked.Increment(ref _temporarySequence):x}{extension}";

    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
}
