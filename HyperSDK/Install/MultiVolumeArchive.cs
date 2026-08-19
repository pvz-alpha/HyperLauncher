using Microsoft.Win32.SafeHandles;
using SharpCompress.Archives;
using SharpCompress.Archives.Zip;
using SharpCompress.Readers;

namespace HyperSDK.Install;

internal sealed class MultiVolumeReadStream : Stream
{
    private readonly FileStream[] _parts;
    private readonly long[] _starts;
    private readonly long _length;
    private long _position;

    public MultiVolumeReadStream(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException("At least one archive volume is required.", nameof(paths));

        _parts = new FileStream[paths.Count];
        _starts = new long[paths.Count];

        try
        {
            for (var i = 0; i < paths.Count; i++)
            {
                _starts[i] = _length;
                var stream = new FileStream(
                    LongPath.Io(paths[i]), FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
                _parts[i] = stream;
                _length = checked(_length + stream.Length);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var total = 0;
        while (!buffer.IsEmpty && _position < _length)
        {
            var index = FindPart(_position);
            var offset = _position - _starts[index];
            var available = _parts[index].Length - offset;
            var requested = (int)Math.Min(buffer.Length, available);
            var read = RandomAccess.Read(_parts[index].SafeFileHandle, buffer[..requested], offset);
            if (read <= 0) throw new EndOfStreamException($"Archive volume {index + 1} ended unexpectedly.");

            _position += read;
            total += read;
            buffer = buffer[read..];
        }

        return total;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var total = 0;
        while (!buffer.IsEmpty && _position < _length)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var index = FindPart(_position);
            var offset = _position - _starts[index];
            var available = _parts[index].Length - offset;
            var requested = (int)Math.Min(buffer.Length, available);
            var read = await RandomAccess
                .ReadAsync(_parts[index].SafeFileHandle, buffer[..requested], offset, cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0) throw new EndOfStreamException($"Archive volume {index + 1} ended unexpectedly.");

            _position += read;
            total += read;
            buffer = buffer[read..];
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (next < 0) throw new IOException("Attempted to seek before the first archive volume.");
        _position = next;
        return next;
    }

    private int FindPart(long position)
    {
        var index = Array.BinarySearch(_starts, position);
        return index >= 0 ? index : ~index - 1;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var part in _parts) part?.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var part in _parts)
        {
            if (part is not null) await part.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }
}

public static class EncryptedArchiveExtractor
{
    public static async Task<ExtractionReport> ExtractAsync(
        IReadOnlyList<string> volumePaths,
        string password,
        string destinationRoot,
        ZipSlipPolicy policy = ZipSlipPolicy.Fail,
        IProgress<ArchiveEntryProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(volumePaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var root = LongPath.Full(destinationRoot);
        DurableFile.EnsureDirectory(root);

        await using var volumes = new MultiVolumeReadStream(volumePaths);
        using var archive = ZipArchive.OpenArchive(volumes, new ReaderOptions
        {
            Password = password,
            LeaveStreamOpen = true,
        });

        var rejected = new List<RejectedEntry>();
        var ancestorCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = archive.Entries.Where(static entry => !entry.IsDirectory).Sum(static entry => entry.Size);
        var files = 0;
        var directories = 0;
        long bytes = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var entryName = entry.Key ?? "";

            if (!PathSafety.TryResolve(root, entryName, out var target, out _, out var reason, ancestorCache))
            {
                if (policy == ZipSlipPolicy.Fail)
                    throw new ZipSlipException(volumePaths[0], entryName, reason);
                rejected.Add(new RejectedEntry(entryName, reason));
                continue;
            }

            if (entry.IsDirectory)
            {
                DurableFile.EnsureDirectory(target);
                directories++;
                continue;
            }

            DurableFile.EnsureDirectory(Path.GetDirectoryName(target));
            var temporary = target + ".extracting-" + Guid.NewGuid().ToString("N");

            try
            {
                await using (var source = await entry.OpenEntryStreamAsync(ct).ConfigureAwait(false))
                await using (var output = DurableFile.CreateWrite(temporary))
                {
                    var copied = await CopyAsync(source, output, ct).ConfigureAwait(false);
                    if (copied != entry.Size)
                    {
                        throw new InvalidDataException(
                            $"Archive entry '{entryName}' produced {copied} bytes, expected {entry.Size}.");
                    }

                    output.Flush(flushToDisk: true);
                    bytes += copied;
                }

                File.Move(LongPath.Io(temporary), LongPath.Io(target), overwrite: true);
            }
            catch
            {
                DurableFile.TryDelete(temporary);
                throw;
            }

            files++;
            progress?.Report(new ArchiveEntryProgress(entryName, entry.Size, bytes, totalBytes));
        }

        return new ExtractionReport
        {
            ArchivePath = volumePaths[0],
            FilesWritten = files,
            DirectoriesCreated = directories,
            BytesWritten = bytes,
            Rejected = rejected,
        };
    }

    private static async Task<long> CopyAsync(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = new byte[DurableFile.CopyBufferSize];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }

        return total;
    }
}
