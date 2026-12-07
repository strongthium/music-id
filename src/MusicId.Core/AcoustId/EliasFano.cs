using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Sorted doc numbers in about 2 + log2(docs / n) bits each (Elias-Fano): each number's low bits are written as they
/// are, and its high bits as a unary count. A list's size follows from n and the number of docs, so a directory needs
/// only each list's length. Lists are always read whole.
/// </summary>
internal static unsafe class EliasFano
{
    public static int LowBits(long count, long universe) =>
        universe > count ? BitOperations.Log2((ulong)(universe / count)) : 0;

    /// <summary>The bits a list of <paramref name="count"/> numbers below <paramref name="universe"/> takes.</summary>
    public static long Size(long count, long universe)
    {
        if (count == 0) return 0;
        int low = LowBits(count, universe);
        return count * low + count + ((universe - 1) >> low) + 1;
    }

    public static void Write(BitWriter output, ReadOnlySpan<int> docs, long universe)
    {
        if (docs.IsEmpty) return;
        int low = LowBits(docs.Length, universe);
        long start = output.Position;
        if (low > 0)
        {
            ulong mask = (1UL << low) - 1;
            foreach (var doc in docs) output.Write((ulong)doc & mask, low);
        }
        long high = 0;
        for (int i = 0; i < docs.Length; i++)
        {
            long bucket = (long)docs[i] >> low;
            output.Skip(bucket - high);   // a zero for each bucket passed
            output.Write(1, 1);
            high = bucket;
        }
        // Pad to the computed size, so the next list starts where the directory says.
        output.Skip(start + Size(docs.Length, universe) - output.Position);
    }

    /// <summary>Reads a list of <paramref name="count"/> numbers starting at bit <paramref name="position"/>.</summary>
    public static void Read(byte* bits, long position, int count, long universe, Span<int> docs)
    {
        if (count == 0) return;
        int low = LowBits(count, universe);
        long highStart = position + (long)count * low;
        long at = highStart;
        long bucket = 0;
        for (int i = 0; i < count; i++)
        {
            // Find the next set bit: each zero before it moves to the next bucket.
            while (true)
            {
                ulong word = Peek64(bits, at);
                if (word == 0) { bucket += 64; at += 64; continue; }
                int zeros = BitOperations.TrailingZeroCount(word);
                bucket += zeros;
                at += zeros + 1;
                break;
            }
            long lowPart = low > 0 ? (long)(Peek64(bits, position + (long)i * low) & ((1UL << low) - 1)) : 0;
            docs[i] = (int)((bucket << low) | lowPart);
        }
    }

    // 64 bits from any bit position; the data is padded with 16 bytes past its end.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Peek64(byte* bits, long position)
    {
        byte* at = bits + (position >> 3);
        int shift = (int)(position & 7);
        ulong word = Unsafe.ReadUnaligned<ulong>(at);
        return shift == 0 ? word : (word >> shift) | ((ulong)at[8] << (64 - shift));
    }
}

/// <summary>Writes bits from the low bit of each byte, into a growing buffer.</summary>
internal sealed class BitWriter
{
    byte[] buffer = new byte[1 << 16];
    ulong pending;
    int pendingBits;
    long flushedBytes;

    public long Position => flushedBytes * 8 + pendingBits;

    public void Write(ulong value, int bits)
    {
        if (bits == 0) return;
        if (pendingBits + bits <= 64)
        {
            pending |= value << pendingBits;
            pendingBits += bits;
            if (pendingBits == 64) Spill();
            return;
        }
        int first = 64 - pendingBits;
        pending |= value << pendingBits;
        pendingBits = 64;
        Spill();
        pending = value >> first;
        pendingBits = bits - first;
    }

    public void Skip(long bits)
    {
        while (bits > 0)
        {
            int step = (int)Math.Min(bits, 64 - pendingBits);
            pendingBits += step;
            bits -= step;
            if (pendingBits == 64) Spill();
        }
    }

    void Spill()
    {
        Ensure(flushedBytes + 8);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan((int)flushedBytes), pending);
        flushedBytes += 8;
        pending = 0;
        pendingBits = 0;
    }

    void Ensure(long length)
    {
        if (length > buffer.Length) Array.Resize(ref buffer, (int)Math.Min(Array.MaxLength, Math.Max(length, (long)buffer.Length * 2)));
    }

    /// <summary>Pads to a whole byte and returns the bytes written.</summary>
    public ReadOnlySpan<byte> Finish()
    {
        int bytes = (pendingBits + 7) / 8;
        Ensure(flushedBytes + 8);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan((int)flushedBytes), pending);
        flushedBytes += bytes;
        pending = 0;
        pendingBits = 0;
        return buffer.AsSpan(0, (int)flushedBytes);
    }
}
