namespace Strongthium.MusicId.MusicBrainz;

/// <summary>
/// The strings of a build, each kept once: UTF-8, after its length as a variable-length number. A string is named by
/// its offset in the pool, below 4 GB; offset 0 is the empty string, which stands for none. The pool is held in 64 MB
/// pieces that a string never straddles, and is written out as one file whose offsets are the same.
/// </summary>
internal sealed class StringPool
{
    public const int ChunkSize = 64 << 20;
    private readonly List<byte[]> chunks = [new byte[ChunkSize]];
    private int used = 1; // offset 0: the empty string, a zero length
    private uint[] slots = new uint[1 << 20];
    private int count;

    public long Size => (long)(chunks.Count - 1) * ChunkSize + used;

    public int Count => count;

    public uint Add(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) return 0;
        var hash = Hash(utf8);
        var mask = slots.Length - 1;
        var slot = hash & mask;
        while (slots[slot] != 0)
        {
            if (Equal(slots[slot], utf8)) return slots[slot];
            slot = (slot + 1) & mask;
        }

        var needed = VarintSize(utf8.Length) + utf8.Length;
        if (needed > ChunkSize) throw new InvalidDataException($"A string of {utf8.Length:N0} bytes is too long to keep.");
        if (used + needed > ChunkSize)
        {
            chunks.Add(new byte[ChunkSize]);
            used = 0;
        }
        var offset = (long)(chunks.Count - 1) * ChunkSize + used;
        if (offset > uint.MaxValue) throw new InvalidDataException("The strings take more than 4 GB, which music-id's files can't hold.");
        var chunk = chunks[^1];
        used += WriteVarint(chunk.AsSpan(used), utf8.Length);
        utf8.CopyTo(chunk.AsSpan(used));
        used += utf8.Length;

        slots[slot] = (uint)offset;
        if (++count > slots.Length * 6 / 10) Grow();
        return (uint)offset;
    }

    public ReadOnlySpan<byte> Get(uint offset)
    {
        if (offset == 0) return [];
        var chunk = chunks[(int)(offset / ChunkSize)];
        var at = (int)(offset % ChunkSize);
        var length = ReadVarint(chunk, ref at);
        return chunk.AsSpan(at, length);
    }

    public void WriteTo(Stream stream)
    {
        for (var i = 0; i < chunks.Count; i++) stream.Write(chunks[i], 0, i == chunks.Count - 1 ? used : ChunkSize);
    }

    private bool Equal(uint offset, ReadOnlySpan<byte> utf8) => Get(offset).SequenceEqual(utf8);

    private static int Hash(ReadOnlySpan<byte> utf8)
    {
        var hash = new HashCode();
        hash.AddBytes(utf8);
        return hash.ToHashCode() & int.MaxValue;
    }

    /// <summary>Doubles the table. Only offsets are kept in it, to keep it small, so each string's hash is worked out
    /// again from the pool.</summary>
    private void Grow()
    {
        var bigger = new uint[slots.Length * 2];
        var mask = bigger.Length - 1;
        foreach (var offset in slots)
        {
            if (offset == 0) continue;
            var slot = Hash(Get(offset)) & mask;
            while (bigger[slot] != 0) slot = (slot + 1) & mask;
            bigger[slot] = offset;
        }
        slots = bigger;
    }

    /// <summary>Lets the dedupe table go once no more strings will be added.</summary>
    public void Freeze() => slots = [];

    /// <summary>Lets the strings go once they're written.</summary>
    public void Release()
    {
        chunks.Clear();
        used = 0;
    }

    private static int VarintSize(int value) => value < 0x80 ? 1 : value < 0x4000 ? 2 : value < 0x200000 ? 3 : value < 0x10000000 ? 4 : 5;

    private static int WriteVarint(Span<byte> to, int value)
    {
        var i = 0;
        var v = (uint)value;
        while (v >= 0x80)
        {
            to[i++] = (byte)(v | 0x80);
            v >>= 7;
        }
        to[i++] = (byte)v;
        return i;
    }

    public static int ReadVarint(ReadOnlySpan<byte> from, ref int at)
    {
        var value = 0;
        var shift = 0;
        while (true)
        {
            var b = from[at++];
            value |= (b & 0x7F) << shift;
            if (b < 0x80) return value;
            shift += 7;
        }
    }
}
