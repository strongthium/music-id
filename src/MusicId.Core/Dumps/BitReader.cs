using System.Runtime.CompilerServices;

namespace Strongthium.MusicId.Dumps;

/// <summary>Reads bits from a byte array, most significant bit first, as bzip2 writes them. Past the end it reads
/// zeros, and <see cref="Overrun"/> says so: a block that needs more bits than there are isn't whole.</summary>
internal sealed class BitReader
{
    private readonly byte[] data;
    private readonly int length;
    private ulong buffer;
    private int count;
    private int next;
    private int padding;

    /// <param name="startBit">The bit of <paramref name="data"/> to start at, from its first byte's highest bit.</param>
    public BitReader(byte[] data, int length, long startBit = 0)
    {
        this.data = data;
        this.length = length;
        next = (int)(startBit >> 3);
        Refill();
        Skip((int)(startBit & 7));
    }

    /// <summary>The bit position reached, from the array's first bit.</summary>
    public long Position => ((long)next + padding) * 8 - count;

    /// <summary>Whether more bits were read than the array holds.</summary>
    public bool Overrun => Position > (long)length * 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        while (count <= 56)
        {
            if (next < length) buffer = (buffer << 8) | data[next++];
            else
            {
                buffer <<= 8;
                padding++;
            }
            count += 8;
        }
    }

    /// <summary>The next <paramref name="bits"/> bits (1 to 32), without moving past them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Peek(int bits)
    {
        if (count < bits) Refill();
        return (uint)(buffer >> (count - bits)) & (uint)((1UL << bits) - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int bits)
    {
        if (count < bits) Refill();
        count -= bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int bits)
    {
        var value = Peek(bits);
        count -= bits;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBit() => Read(1) != 0;

    public ulong Read48() => ((ulong)Read(24) << 24) | Read(24);
}
