using System.Buffers;
using System.IO.Compression;
using System.Text;

namespace HyperSDK.Install;

public sealed class ManagedSingleStreamPatchApplier : IPatchApplier
{
    private const long MaxStepMemory = 256L * 1024 * 1024;

    public string Name => "managed-hdiffsf20";

    public bool CanApply(PatchDescriptor descriptor) =>
        descriptor.BaseSize >= 0 && descriptor.TargetSize >= 0 && descriptor.PatchSize >= 0 &&
        PatchFormats.Detect(descriptor.PatchPath) == PatchFormat.HDiffSingleCompressed;

    public async Task<PatchResult> ApplyAsync(
        PatchDescriptor descriptor, string outputPath, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!CanApply(descriptor)) return PatchResult.Rejected("the patch is not an HDIFFSF20 stream");

        var temporary = LongPath.Full(outputPath) + ".patching-" + Guid.NewGuid().ToString("N");
        DurableFile.EnsureDirectory(Path.GetDirectoryName(temporary));

        try
        {
            await using var patch = new FileStream(
                LongPath.Io(descriptor.PatchPath), FileMode.Open, FileAccess.Read, FileShare.Read,
                DurableFile.CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var old = new FileStream(
                LongPath.Io(descriptor.BasePath), FileMode.Open, FileAccess.Read, FileShare.Read,
                DurableFile.CopyBufferSize, FileOptions.Asynchronous | FileOptions.RandomAccess);

            var header = await ReadHeaderAsync(patch, ct).ConfigureAwait(false);
            if (header.OldSize != old.Length || header.OldSize != descriptor.BaseSize)
                return PatchResult.Rejected("the base file size does not match the HDIFFSF20 header");
            if (header.NewSize != descriptor.TargetSize)
                return PatchResult.Rejected("the target size does not match the HDIFFSF20 header");
            if (header.StepMemory < 0 || header.StepMemory > MaxStepMemory)
                return PatchResult.Rejected("the HDIFFSF20 step buffer is outside the supported limit");

            await using (var output = new FileStream(
                             LongPath.Io(temporary), FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             DurableFile.CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await ApplyBodyAsync(patch, old, output, header, bytesDelta, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            File.Move(LongPath.Io(temporary), LongPath.Io(outputPath), overwrite: true);
            return PatchResult.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
        {
            return PatchResult.Rejected(ex.Message);
        }
        finally
        {
            DurableFile.TryDelete(temporary);
        }
    }

    private static async Task ApplyBodyAsync(
        Stream patch, FileStream old, Stream output, Header header,
        IProgress<long>? progress, CancellationToken ct)
    {
        using var bodySlice = new LimitedReadStream(
            patch, header.CompressedSize == 0 ? header.UncompressedSize : header.CompressedSize);
        using Stream body = header.Compression switch
        {
            "" when header.CompressedSize == 0 => bodySlice,
            "zlib" when header.CompressedSize > 0 =>
                new ZLibStream(bodySlice, CompressionMode.Decompress, leaveOpen: true),
            _ => throw new InvalidDataException(
                $"HDIFFSF20 compression '{header.Compression}' is not supported."),
        };

        var coversRemaining = header.CoverCount;
        long lastOldEnd = 0;
        long lastNewEnd = 0;
        var copyBuffer = ArrayPool<byte>.Shared.Rent(DurableFile.CopyBufferSize);
        try
        {
            while (coversRemaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                var coverSize = checked((long)await PackedUInt.ReadAsync(body, 0, ct).ConfigureAwait(false));
                var rleSize = checked((long)await PackedUInt.ReadAsync(body, 0, ct).ConfigureAwait(false));
                if (coverSize < 0 || rleSize < 0 || coverSize + rleSize > header.StepMemory)
                    throw new InvalidDataException("HDIFFSF20 step buffers exceed the declared step memory.");

                var combinedSize = checked((int)(coverSize + rleSize));
                var step = ArrayPool<byte>.Shared.Rent(Math.Max(1, combinedSize));
                try
                {
                    await body.ReadExactlyAsync(step.AsMemory(0, combinedSize), ct).ConfigureAwait(false);
                    var covers = new BufferReader(step, 0, checked((int)coverSize));
                    var rle = new RleZeroReader(
                        step, checked((int)coverSize), checked((int)rleSize));

                    while (!covers.IsEmpty)
                    {
                        var sign = covers.PeekTag(1);
                        var oldDelta = checked((long)covers.ReadUInt(1));
                        var newDelta = checked((long)covers.ReadUInt(0));
                        var length = checked((long)covers.ReadUInt(0));

                        var oldPosition = sign == 0
                            ? checked(lastOldEnd + oldDelta)
                            : checked(lastOldEnd - oldDelta);
                        var newPosition = checked(lastNewEnd + newDelta);
                        if (oldPosition < 0 || newPosition < lastNewEnd ||
                            length < 0 || oldPosition > old.Length - length ||
                            newPosition > header.NewSize - length)
                            throw new InvalidDataException("HDIFFSF20 contains an out-of-range cover.");

                        await CopyLiteralAsync(
                            body, output, newPosition - lastNewEnd, copyBuffer, progress, ct).ConfigureAwait(false);
                        await AddOldAsync(
                            old, output, oldPosition, length, rle, copyBuffer, progress, ct).ConfigureAwait(false);

                        lastOldEnd = checked(oldPosition + length);
                        lastNewEnd = checked(newPosition + length);
                        coversRemaining--;
                        if (coversRemaining < 0)
                            throw new InvalidDataException("HDIFFSF20 contains more covers than declared.");
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(step);
                }
            }

            if (lastNewEnd != header.NewSize || output.Position != header.NewSize)
                throw new InvalidDataException(
                    $"HDIFFSF20 produced {output.Position} bytes, expected {header.NewSize}.");

            var extra = new byte[1];
            if (await body.ReadAsync(extra, ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("HDIFFSF20 contains trailing uncompressed data.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
        }
    }

    private static async Task CopyLiteralAsync(
        Stream source, Stream output, long count, byte[] buffer,
        IProgress<long>? progress, CancellationToken ct)
    {
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var take = (int)Math.Min(count, buffer.Length);
            await source.ReadExactlyAsync(buffer.AsMemory(0, take), ct).ConfigureAwait(false);
            await output.WriteAsync(buffer.AsMemory(0, take), ct).ConfigureAwait(false);
            count -= take;
            progress?.Report(take);
        }
    }

    private static async Task AddOldAsync(
        FileStream old, Stream output, long position, long count, RleZeroReader rle,
        byte[] buffer, IProgress<long>? progress, CancellationToken ct)
    {
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var take = (int)Math.Min(count, buffer.Length);
            var read = await RandomAccess.ReadAsync(
                old.SafeFileHandle, buffer.AsMemory(0, take), position, ct).ConfigureAwait(false);
            if (read != take) throw new EndOfStreamException("The HDIFFSF20 base file ended unexpectedly.");

            rle.AddTo(buffer.AsSpan(0, take));
            await output.WriteAsync(buffer.AsMemory(0, take), ct).ConfigureAwait(false);
            position += take;
            count -= take;
            progress?.Report(take);
        }
    }

    private static async Task<Header> ReadHeaderAsync(Stream input, CancellationToken ct)
    {
        var format = await ReadAsciiUntilAsync(input, (byte)'&', 32, ct).ConfigureAwait(false);
        if (!string.Equals(format, "HDIFFSF20", StringComparison.Ordinal))
            throw new InvalidDataException("The patch is not an HDIFFSF20 stream.");

        var compression = await ReadAsciiUntilAsync(input, 0, 64, ct).ConfigureAwait(false);
        var newSize = checked((long)await PackedUInt.ReadAsync(input, 0, ct).ConfigureAwait(false));
        var oldSize = checked((long)await PackedUInt.ReadAsync(input, 0, ct).ConfigureAwait(false));
        var coverCount = checked((long)await PackedUInt.ReadAsync(input, 0, ct).ConfigureAwait(false));
        var stepMemory = checked((long)await PackedUInt.ReadAsync(input, 0, ct).ConfigureAwait(false));
        var uncompressedSize = checked((long)await PackedUInt.ReadAsync(input, 0, ct).ConfigureAwait(false));
        var compressedSize = checked((long)await PackedUInt.ReadAsync(input, 0, ct).ConfigureAwait(false));

        if (newSize < 0 || oldSize < 0 || coverCount < 0 || stepMemory < 0 ||
            uncompressedSize < 0 || compressedSize < 0 || compressedSize > uncompressedSize)
            throw new InvalidDataException("The HDIFFSF20 header contains invalid sizes.");

        return new Header(
            compression, newSize, oldSize, coverCount, stepMemory, uncompressedSize, compressedSize);
    }

    private static async Task<string> ReadAsciiUntilAsync(
        Stream input, byte terminator, int maxBytes, CancellationToken ct)
    {
        var bytes = new byte[maxBytes];
        for (var i = 0; i < maxBytes; i++)
        {
            var read = await input.ReadAsync(bytes.AsMemory(i, 1), ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The HDIFFSF20 header ended unexpectedly.");
            if (bytes[i] == terminator) return Encoding.ASCII.GetString(bytes, 0, i);
        }

        throw new InvalidDataException("The HDIFFSF20 header string is too long.");
    }

    private readonly record struct Header(
        string Compression, long NewSize, long OldSize, long CoverCount,
        long StepMemory, long UncompressedSize, long CompressedSize);

    private static class PackedUInt
    {
        public static async ValueTask<ulong> ReadAsync(Stream input, int tagBits, CancellationToken ct)
        {
            var one = new byte[1];
            await input.ReadExactlyAsync(one, ct).ConfigureAwait(false);
            var code = one[0];
            var continuationBit = 1 << (7 - tagBits);
            ulong value = (ulong)(code & (continuationBit - 1));

            while ((code & continuationBit) != 0)
            {
                await input.ReadExactlyAsync(one, ct).ConfigureAwait(false);
                code = one[0];
                if (value > (ulong.MaxValue >> 7)) throw new OverflowException("Packed integer overflow.");
                value = (value << 7) | (uint)(code & 0x7f);
                continuationBit = 0x80;
            }

            return value;
        }
    }

    private sealed class BufferReader
    {
        private readonly byte[] _source;
        private readonly int _end;
        private int _offset;

        public BufferReader(byte[] source, int offset, int count)
        {
            _source = source;
            _offset = offset;
            _end = checked(offset + count);
        }

        public bool IsEmpty => _offset == _end;

        public int PeekTag(int tagBits)
        {
            if (IsEmpty) throw new InvalidDataException("Packed integer is truncated.");
            return _source[_offset] >> (8 - tagBits);
        }

        public ulong ReadUInt(int tagBits)
        {
            if (IsEmpty) throw new InvalidDataException("Packed integer is truncated.");
            var code = _source[_offset++];
            var continuationBit = 1 << (7 - tagBits);
            ulong value = (ulong)(code & (continuationBit - 1));

            while ((code & continuationBit) != 0)
            {
                if (IsEmpty) throw new InvalidDataException("Packed integer is truncated.");
                code = _source[_offset++];
                if (value > (ulong.MaxValue >> 7)) throw new OverflowException("Packed integer overflow.");
                value = (value << 7) | (uint)(code & 0x7f);
                continuationBit = 0x80;
            }

            return value;
        }

        public byte ReadByte()
        {
            if (IsEmpty) throw new InvalidDataException("HDIFFSF20 RLE data is truncated.");
            return _source[_offset++];
        }
    }

    private sealed class RleZeroReader
    {
        private readonly BufferReader _reader;
        private long _zeros;
        private long _values;
        private bool _readZeros = true;

        public RleZeroReader(byte[] source, int offset, int count) =>
            _reader = new BufferReader(source, offset, count);

        public void AddTo(Span<byte> destination)
        {
            var offset = 0;
            var emptyRuns = 0;
            while (offset < destination.Length)
            {
                if (_zeros > 0)
                {
                    var take = (int)Math.Min(_zeros, destination.Length - offset);
                    offset += take;
                    _zeros -= take;
                    emptyRuns = 0;
                    continue;
                }

                if (_values > 0)
                {
                    var take = (int)Math.Min(_values, destination.Length - offset);
                    for (var i = 0; i < take; i++)
                        destination[offset + i] = unchecked((byte)(destination[offset + i] + _reader.ReadByte()));
                    offset += take;
                    _values -= take;
                    emptyRuns = 0;
                    continue;
                }

                var length = checked((long)_reader.ReadUInt(0));
                if (_readZeros) _zeros = length;
                else _values = length;
                _readZeros = !_readZeros;
                if (length == 0 && ++emptyRuns > 2)
                    throw new InvalidDataException("HDIFFSF20 contains empty RLE runs without progress.");
            }
        }
    }

    private sealed class LimitedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _remaining;

        public LimitedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _length = length;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0) return 0;
            var read = _inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            var read = await _inner.ReadAsync(
                buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
