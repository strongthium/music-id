using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Strongthium.MusicId.Dumps;

/// <summary>
/// Reads a bzip2 file, or several bzip2 streams one after another (as pbzip2 writes them), decoding its blocks on
/// several threads at once.
/// </summary>
/// <remarks>
/// A bzip2 block starts with a 48-bit magic number that isn't aligned to a byte. The file is read in order and cut at
/// each place the magic number appears; each piece is decoded on its own thread, and the pieces are put back in order.
/// The magic number can also turn up by chance inside compressed data (about once in 2^48 bits): the block before such
/// a cut then doesn't decode to its end, so it's joined to the next piece and decoded again. Every block's CRC is
/// checked, and every stream's CRC of its blocks.
/// </remarks>
public sealed class Bzip2Stream : Stream
{
    private const int ChunkSize = 8 << 20;
    private const int MaxPieceWithoutMagic = 64 << 20;
    private const int MaxJoins = 8;

    private readonly Stream source;
    private readonly bool leaveOpen;
    private readonly int threads;
    private readonly Channel<(Piece Piece, Task<Decoded> Decoding)> pieces;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentBag<Bzip2Block> decoders = [];
    // Every block's bytes, in and out, go through buffers used again and again: 26 GB of fresh buffers would pile up
    // in the large object heap between full collections.
    private readonly ConcurrentBag<BlockOutput> outputs = [];
    private readonly Task producer;
    private readonly long[] extraCuts;
    private Decoded? current;
    private int currentAt;
    private uint streamCrc;
    private long sourceRead;
    private bool finished;

    /// <param name="threads">How many blocks to decode at once: 0 for one per processor.</param>
    public Bzip2Stream(Stream source, int threads = 0, bool leaveOpen = false) : this(source, threads, leaveOpen, [])
    {
    }

    /// <param name="extraCuts">For the tests: bit positions to cut at as well, as if the magic number had turned up there
    /// by chance.</param>
    internal Bzip2Stream(Stream source, int threads, bool leaveOpen, long[] extraCuts)
    {
        this.extraCuts = extraCuts;
        this.source = source;
        this.leaveOpen = leaveOpen;
        this.threads = threads > 0 ? threads : Environment.ProcessorCount;
        pieces = Channel.CreateBounded<(Piece, Task<Decoded>)>(new BoundedChannelOptions(this.threads * 2) { SingleReader = true, SingleWriter = true });
        producer = Task.Run(ProduceAsync);
    }

    /// <summary>How many bytes of the compressed file have been read, for progress.</summary>
    public long CompressedRead => Interlocked.Read(ref sourceRead);

    /// <summary>A piece of the file, from one magic number to the next: its bytes start at the byte holding the first
    /// bit, <see cref="StartBit"/> bits in.</summary>
    private sealed record Piece(long StartByte, byte[] Bytes, int Length, int StartBit, long Bits, bool Last);

    /// <summary>A piece decoded: its bytes, its block's CRC, and what follows the block in it.</summary>
    private sealed record Decoded(BlockOutput? Output, uint Crc, bool EndOfStream, uint StreamCrc, string? Problem);

    // ---- Cutting the file into pieces ----

    private async Task ProduceAsync()
    {
        try
        {
            var buffer = new byte[ChunkSize * 2];
            var length = 0;
            long bufferStart = 0;   // the file's byte at buffer[0]
            long scanned = 0;       // the file's bytes searched already
            long? open = null;      // the bit where the piece being gathered starts
            var header = false;

            while (true)
            {
                if (buffer.Length - length < ChunkSize)
                {
                    // Keep only what the open piece needs.
                    var keep = open is { } start ? (int)(start / 8 - bufferStart) : Math.Max(0, length - 8);
                    var needed = length - keep + ChunkSize;
                    var target = needed > buffer.Length ? new byte[Math.Max(buffer.Length * 2, needed)] : buffer;
                    Buffer.BlockCopy(buffer, keep, target, 0, length - keep);
                    buffer = target;
                    length -= keep;
                    bufferStart += keep;
                }
                var read = await source.ReadAsync(buffer.AsMemory(length, ChunkSize), stop.Token);
                Interlocked.Add(ref sourceRead, read);
                length += read;

                if (!header)
                {
                    if (length < 4 && read > 0) continue;
                    if (length < 4 || buffer[0] != 'B' || buffer[1] != 'Z' || buffer[2] != 'h' || buffer[3] is < (byte)'1' or > (byte)'9')
                        throw new InvalidDataException("This isn't a bzip2 file: it doesn't start with BZh.");
                    header = true;
                }

                // Magic numbers in what's new, with enough of what came before for one to straddle chunks.
                var from = Math.Max(0, (int)(scanned - bufferStart) - 7);
                var to = read == 0 ? length - 6 : length - 7;
                var found = FindMagic(buffer, length, from, Math.Max(from, to), bufferStart);
                found.AddRange(extraCuts.Where(cut => cut >= (bufferStart + from) * 8 && cut < (bufferStart + Math.Max(from, to)) * 8 && !found.Contains(cut)).ToList());
                found.Sort();
                foreach (var bit in found)
                {
                    if (open is { } start && bit > start)
                        await EmitAsync(Cut(buffer, bufferStart, start, bit, last: false));
                    if (open is null || bit > open) open = bit;
                }
                scanned = bufferStart + Math.Max(from, to);

                if (open is { } gathering && (bufferStart + length) - gathering / 8 > MaxPieceWithoutMagic)
                    throw new InvalidDataException("This bzip2 file is damaged: there's no block for 64 MB.");
                if (read == 0)
                {
                    if (open is not { } last) throw new InvalidDataException("This bzip2 file has no blocks.");
                    await EmitAsync(Cut(buffer, bufferStart, last, (bufferStart + length) * 8, last: true));
                    break;
                }
            }
            pieces.Writer.Complete();
        }
        catch (Exception exception)
        {
            pieces.Writer.Complete(exception);
        }
    }

    private static Piece Cut(byte[] buffer, long bufferStart, long startBit, long endBit, bool last)
    {
        var first = startBit / 8;
        var end = (endBit + 7) / 8;
        var length = (int)(end - first);
        var bytes = ArrayPool<byte>.Shared.Rent(length);
        Buffer.BlockCopy(buffer, (int)(first - bufferStart), bytes, 0, length);
        return new Piece(first, bytes, length, (int)(startBit & 7), endBit - startBit, last);
    }

    private async Task EmitAsync(Piece piece)
    {
        var decoding = Task.Run(() => Decode(piece), stop.Token);
        await pieces.Writer.WriteAsync((piece, decoding), stop.Token);
    }

    /// <summary>The bit positions in the file, in order, where the block magic number starts within
    /// buffer[from..to). It's searched for at each of the eight bit offsets, by the four whole bytes it has at each.</summary>
    private static List<long> FindMagic(byte[] buffer, int length, int from, int to, long bufferStart)
    {
        var found = new ConcurrentBag<long>();
        Parallel.For(0, 8, shift =>
        {
            // The magic number at this bit offset, in a 56-bit window: bytes 1 to 4 of the window are all magic.
            var window = Bzip2Block.BlockMagic << (8 - shift);
            Span<byte> needle = stackalloc byte[4];
            for (var k = 0; k < 4; k++) needle[k] = (byte)(window >> (48 - 8 * (k + 1)));
            var span = buffer.AsSpan(0, length);
            var at = from + 1;
            while (at < to + 1)
            {
                var hit = span[at..Math.Min(span.Length, to + 4)].IndexOf(needle);
                if (hit < 0) break;
                var windowStart = at + hit - 1;
                var bit = (bufferStart + windowStart) * 8 + shift;
                if (Bits48(span, windowStart, shift) == Bzip2Block.BlockMagic) found.Add(bit);
                at += hit + 1;
            }
        });
        var list = found.ToList();
        list.Sort();
        return list;
    }

    private static ulong Bits48(ReadOnlySpan<byte> span, int at, int shift)
    {
        ulong value = 0;
        for (var k = 0; k < 7; k++) value = (value << 8) | (at + k < span.Length ? span[at + k] : 0u);
        return (value >> (8 - shift)) & 0xFFFF_FFFF_FFFF;
    }

    // ---- Decoding a piece ----

    private Decoded Decode(Piece piece)
    {
        var decoder = decoders.TryTake(out var reused) ? reused : new Bzip2Block();
        try
        {
            var bits = new BitReader(piece.Bytes, piece.Length, piece.StartBit);
            var output = outputs.TryTake(out var spare) ? spare : new BlockOutput();
            output.Length = 0;
            uint crc;
            try
            {
                crc = decoder.Decode(bits, output);
            }
            catch (Bzip2Block.BadBlock bad)
            {
                outputs.Add(output);
                return new Decoded(null, 0, false, 0, bad.Message);
            }
            var decoded = Tail(piece, bits, output, crc);
            if (decoded.Output is null) outputs.Add(output);
            return decoded;
        }
        finally
        {
            decoders.Add(decoder);
        }
    }

    /// <summary>What follows a block in its piece: nothing, or the end of its stream (magic number, CRC, padding to a
    /// byte), and then the next stream's header. Anything else means the piece was cut in the wrong place.</summary>
    private static Decoded Tail(Piece piece, BitReader bits, BlockOutput output, uint crc)
    {
        var end = piece.StartBit + piece.Bits;
        var at = bits.Position;
        if (at == end) return new Decoded(output, crc, false, 0, null);
        if (end - at < 80) return new Decoded(null, 0, false, 0, "a block ends before its piece does");
        if (bits.Read48() != Bzip2Block.EndMagic) return new Decoded(null, 0, false, 0, "a block is followed by something other than a block");
        var streamCrc = bits.Read(32);
        var padding = (int)((8 - (bits.Position & 7)) & 7);
        if (padding > 0 && bits.Read(padding) != 0) return new Decoded(null, 0, false, 0, "a stream's end isn't padded with zeros");
        var left = end - bits.Position;
        if (left == 0 || piece.Last) return new Decoded(output, crc, true, streamCrc, null); // anything after the last stream is ignored, as bzip2 does
        if (left == 32)
        {
            var header = bits.Read(32);
            if ((header >> 8) == 0x425A68 && (header & 0xFF) is >= '1' and <= '9') return new Decoded(output, crc, true, streamCrc, null);
        }
        return new Decoded(null, 0, false, 0, "a stream's end is followed by something other than a stream");
    }

    // ---- Putting the pieces back in order ----

    private async ValueTask<bool> NextAsync(CancellationToken cancel)
    {
        while (true)
        {
            Piece piece;
            Task<Decoded> decoding;
            if (!await pieces.Reader.WaitToReadAsync(cancel))
            {
                await producer;
                if (pieces.Reader.Completion.IsFaulted) await pieces.Reader.Completion;
                return false;
            }
            if (!pieces.Reader.TryRead(out var next)) continue;
            (piece, decoding) = next;

            var decoded = await decoding;
            var joins = 0;
            while (decoded.Problem is not null)
            {
                // Cut where the magic number turned up by chance: join the next piece on, and decode them together.
                if (++joins > MaxJoins || piece.Last || !await pieces.Reader.WaitToReadAsync(cancel) || !pieces.Reader.TryRead(out var following))
                    throw new InvalidDataException($"This bzip2 file is damaged near byte {piece.StartByte:N0}: {decoded.Problem}.");
                Recycle((await following.Decoding).Output);
                piece = Join(piece, following.Piece);
                decoded = Decode(piece);
            }

            streamCrc = Bzip2Crc.Combine(streamCrc, decoded.Crc);
            if (decoded.EndOfStream)
            {
                if (streamCrc != decoded.StreamCrc) throw new InvalidDataException($"This bzip2 file is damaged near byte {piece.StartByte:N0}: a stream's CRC doesn't match its blocks.");
                streamCrc = 0;
            }
            ArrayPool<byte>.Shared.Return(piece.Bytes);
            if (decoded.Output!.Length == 0)
            {
                Recycle(decoded.Output);
                continue;
            }
            Recycle(current?.Output);
            current = decoded;
            currentAt = 0;
            return true;
        }
    }

    private static Piece Join(Piece first, Piece second)
    {
        var firstBytes = (int)(second.StartByte - first.StartByte);
        var length = firstBytes + second.Length;
        var bytes = ArrayPool<byte>.Shared.Rent(length);
        Buffer.BlockCopy(first.Bytes, 0, bytes, 0, firstBytes);
        Buffer.BlockCopy(second.Bytes, 0, bytes, firstBytes, second.Length);
        ArrayPool<byte>.Shared.Return(first.Bytes);
        ArrayPool<byte>.Shared.Return(second.Bytes);
        return new Piece(first.StartByte, bytes, length, first.StartBit, first.Bits + second.Bits, second.Last);
    }

    private void Recycle(BlockOutput? output)
    {
        if (output is not null) outputs.Add(output);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        if (current is null || currentAt >= current.Output!.Length)
        {
            if (finished || !NextAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult())
            {
                finished = true;
                return 0;
            }
        }
        var available = current!.Output!.Length - currentAt;
        var count = Math.Min(available, buffer.Length);
        current.Output.Buffer.AsSpan(currentAt, count).CopyTo(buffer);
        currentAt += count;
        return count;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        if (current is null || currentAt >= current.Output!.Length)
        {
            if (finished || !await NextAsync(cancellationToken))
            {
                finished = true;
                return 0;
            }
        }
        var available = current!.Output!.Length - currentAt;
        var count = Math.Min(available, buffer.Length);
        current.Output.Buffer.AsMemory(currentAt, count).CopyTo(buffer);
        currentAt += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stop.Cancel();
            try
            {
                producer.Wait();
            }
            catch (AggregateException)
            {
                // Stopped.
            }
            if (!leaveOpen) source.Dispose();
            stop.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
