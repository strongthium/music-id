namespace Strongthium.MusicId.Dumps;

/// <summary>A block's decoded bytes, in a buffer that grows as needed.</summary>
internal sealed class BlockOutput
{
    public byte[] Buffer = new byte[1 << 20];
    public int Length;

    public void Ensure(int more)
    {
        if (Length + more <= Buffer.Length) return;
        var bigger = new byte[Math.Max(Buffer.Length * 2, Length + more)];
        System.Buffer.BlockCopy(Buffer, 0, bigger, 0, Length);
        Buffer = bigger;
    }
}

/// <summary>
/// Decodes one bzip2 block: the Huffman-coded, move-to-front and run-length coded symbols, the inverse
/// Burrows-Wheeler transform, and the first run-length coding, checking the block's CRC. One decoder decodes one block
/// at a time, reusing its tables; several decoders run in parallel on different blocks.
/// </summary>
internal sealed class Bzip2Block
{
    public const ulong BlockMagic = 0x314159265359;
    public const ulong EndMagic = 0x177245385090;
    public const int MaxBlockSize = 900_000;

    private const int MaxGroups = 6;
    private const int MaxAlphabet = 258;
    private const int MaxCodeLength = 20;
    private const int GroupSize = 50;
    private const int MaxSelectors = 18002;
    private const int FastBits = 10;

    private readonly uint[] tt = new uint[MaxBlockSize];
    private readonly byte[] selectors = new byte[MaxSelectors];
    private readonly byte[,] lengths = new byte[MaxGroups, MaxAlphabet];
    private readonly HuffmanTable[] tables = [new(), new(), new(), new(), new(), new()];
    private readonly byte[] seqToUnseq = new byte[256];
    private readonly byte[] mtf = new byte[256];
    private readonly int[] counts = new int[256];

    /// <summary>Thrown for data that isn't a well-formed bzip2 block.</summary>
    public sealed class BadBlock(string message) : IOException(message);

    /// <summary>
    /// Decodes the block that starts at the reader's position (its magic number), appending its bytes to
    /// <paramref name="output"/>, and returns the block's CRC once it has matched the bytes decoded. Throws
    /// <see cref="BadBlock"/> for anything that isn't a whole, intact block.
    /// </summary>
    public uint Decode(BitReader bits, BlockOutput output)
    {
        if (bits.Read48() != BlockMagic) throw new BadBlock("a block doesn't start where it should");
        var storedCrc = bits.Read(32);
        if (bits.ReadBit()) throw new BadBlock("randomized blocks, from bzip2 versions before 0.9.5, aren't supported");
        var origPtr = (int)bits.Read(24);

        // The bytes used in the block.
        var inUse16 = bits.Read(16);
        var used = 0;
        for (var i = 0; i < 16; i++)
        {
            if ((inUse16 & (0x8000u >> i)) == 0) continue;
            var inUse = bits.Read(16);
            for (var j = 0; j < 16; j++)
                if ((inUse & (0x8000u >> j)) != 0) seqToUnseq[used++] = (byte)(i * 16 + j);
        }
        if (used == 0) throw new BadBlock("a block uses no bytes");
        var alphabet = used + 2;

        // The Huffman tables, and which one codes each group of 50 symbols.
        var groups = (int)bits.Read(3);
        if (groups is < 2 or > MaxGroups) throw new BadBlock("a block has a bad number of Huffman tables");
        var selectorCount = (int)bits.Read(15);
        if (selectorCount < 1) throw new BadBlock("a block has no selectors");
        Span<byte> order = stackalloc byte[MaxGroups];
        for (var i = 0; i < groups; i++) order[i] = (byte)i;
        for (var i = 0; i < selectorCount; i++)
        {
            var j = 0;
            while (bits.ReadBit())
                if (++j >= groups) throw new BadBlock("a block has a bad selector");
            // Move to front.
            var value = order[j];
            for (; j > 0; j--) order[j] = order[j - 1];
            order[0] = value;
            if (i < MaxSelectors) selectors[i] = value;
        }
        selectorCount = Math.Min(selectorCount, MaxSelectors);

        for (var t = 0; t < groups; t++)
        {
            var length = (int)bits.Read(5);
            for (var i = 0; i < alphabet; i++)
            {
                while (true)
                {
                    if (length is < 1 or > MaxCodeLength) throw new BadBlock("a block has a bad code length");
                    if (!bits.ReadBit()) break;
                    length += bits.ReadBit() ? -1 : 1;
                }
                lengths[t, i] = (byte)length;
            }
            tables[t].Build(lengths, t, alphabet);
        }

        // The symbols: run lengths of the front byte (RUNA, RUNB), move-to-front positions, and the end of the block.
        for (var i = 0; i < 256; i++) mtf[i] = (byte)i;
        Array.Clear(counts);
        var endOfBlock = used + 1;
        var size = 0;
        var group = -1;
        var left = 0;
        HuffmanTable table = tables[0];
        int Next()
        {
            if (left == 0)
            {
                if (++group >= selectorCount) throw new BadBlock("a block runs past its selectors");
                table = tables[selectors[group]];
                left = GroupSize;
            }
            left--;
            return table.Decode(bits);
        }

        var symbol = Next();
        while (true)
        {
            if (symbol == endOfBlock) break;
            if (symbol <= 1)
            {
                var run = 0;
                var weight = 1;
                do
                {
                    if (weight >= 1 << 21) throw new BadBlock("a block has too long a run");
                    run += weight << symbol;
                    weight <<= 1;
                    symbol = Next();
                }
                while (symbol <= 1);
                var value = seqToUnseq[mtf[0]];
                if (size + run > MaxBlockSize) throw new BadBlock("a block is too big");
                counts[value] += run;
                tt.AsSpan(size, run).Fill(value);
                size += run;
                continue;
            }
            if (symbol >= endOfBlock) throw new BadBlock("a block has a bad symbol");
            var position = symbol - 1;
            var front = mtf[position];
            for (var k = position; k > 0; k--) mtf[k] = mtf[k - 1];
            mtf[0] = front;
            var b = seqToUnseq[front];
            if (size >= MaxBlockSize) throw new BadBlock("a block is too big");
            counts[b]++;
            tt[size++] = b;
            symbol = Next();
        }
        if (bits.Overrun) throw new BadBlock("a block ends past the data");
        if (origPtr >= size) throw new BadBlock("a block's starting point is outside it");

        // The inverse Burrows-Wheeler transform, through the next-byte links in the top 24 bits of tt.
        Span<int> starts = stackalloc int[256];
        var sum = 0;
        for (var i = 0; i < 256; i++)
        {
            starts[i] = sum;
            sum += counts[i];
        }
        for (var i = 0; i < size; i++)
        {
            var b = (int)(tt[i] & 0xff);
            tt[starts[b]++] |= (uint)i << 8;
        }

        // And the first run-length coding: after four equal bytes, the next one is how many more there are.
        var crc = 0xFFFFFFFFu;
        var table32 = Bzip2Crc.Table;
        output.Ensure(size + 64);
        var buffer = output.Buffer;
        var at = output.Length;
        var link = tt[origPtr] >> 8;
        var last = -1;
        var same = 0;
        for (var k = 0; k < size; k++)
        {
            link = tt[link];
            var b = (int)(link & 0xff);
            link >>= 8;
            if (same == 4)
            {
                if (b > 0)
                {
                    if (at + b + (size - k) > buffer.Length)
                    {
                        output.Length = at;
                        output.Ensure(b + (size - k) + 64);
                        buffer = output.Buffer;
                    }
                    buffer.AsSpan(at, b).Fill((byte)last);
                    for (var r = 0; r < b; r++) crc = (crc << 8) ^ table32[(crc >> 24) ^ (uint)last];
                    at += b;
                }
                same = 0;
                last = -1;
                continue;
            }
            if (b == last) same++;
            else
            {
                last = b;
                same = 1;
            }
            if (at >= buffer.Length)
            {
                output.Length = at;
                output.Ensure(size - k + 64);
                buffer = output.Buffer;
            }
            buffer[at++] = (byte)b;
            crc = (crc << 8) ^ table32[(crc >> 24) ^ (uint)b];
        }
        output.Length = at;
        crc = ~crc;
        if (crc != storedCrc) throw new BadBlock("a block's CRC doesn't match its bytes");
        return crc;
    }

    /// <summary>One Huffman table: a lookup of the first 10 bits for the short codes, and canonical decoding for the
    /// rest.</summary>
    private sealed class HuffmanTable
    {
        private readonly ushort[] fast = new ushort[1 << FastBits];
        private readonly byte[] fastLength = new byte[1 << FastBits];
        private readonly int[] firstCode = new int[MaxCodeLength + 2];
        private readonly int[] firstIndex = new int[MaxCodeLength + 2];
        private readonly int[] codeCount = new int[MaxCodeLength + 2];
        private readonly ushort[] symbols = new ushort[MaxAlphabet];
        private int minLength;
        private int maxLength;

        public void Build(byte[,] lengths, int table, int alphabet)
        {
            Array.Clear(codeCount);
            minLength = MaxCodeLength;
            maxLength = 0;
            for (var i = 0; i < alphabet; i++)
            {
                int length = lengths[table, i];
                codeCount[length]++;
                minLength = Math.Min(minLength, length);
                maxLength = Math.Max(maxLength, length);
            }

            // Canonical codes, as bzip2 assigns them: by length, then by symbol.
            var code = 0;
            var index = 0;
            for (var length = 1; length <= MaxCodeLength; length++)
            {
                firstCode[length] = code;
                firstIndex[length] = index;
                code = (code + codeCount[length]) << 1;
                index += codeCount[length];
            }
            Span<int> fill = stackalloc int[MaxCodeLength + 2];
            for (var length = 1; length <= MaxCodeLength; length++) fill[length] = firstIndex[length];
            for (var i = 0; i < alphabet; i++) symbols[fill[lengths[table, i]]++] = (ushort)i;

            Array.Clear(fastLength);
            for (var length = 1; length <= Math.Min(maxLength, FastBits); length++)
            {
                for (var k = 0; k < codeCount[length]; k++)
                {
                    var symbolCode = firstCode[length] + k;
                    var symbol = symbols[firstIndex[length] + k];
                    var from = symbolCode << (FastBits - length);
                    var to = from + (1 << (FastBits - length));
                    for (var e = from; e < to; e++)
                    {
                        fast[e] = symbol;
                        fastLength[e] = (byte)length;
                    }
                }
            }
        }

        public int Decode(BitReader bits)
        {
            var peek = (int)bits.Peek(FastBits);
            int length = fastLength[peek];
            if (length != 0)
            {
                bits.Skip(length);
                return fast[peek];
            }
            for (length = Math.Max(minLength, FastBits + 1); length <= maxLength; length++)
            {
                var value = (int)bits.Peek(length);
                var offset = value - firstCode[length];
                if ((uint)offset < (uint)codeCount[length])
                {
                    bits.Skip(length);
                    return symbols[firstIndex[length] + offset];
                }
            }
            throw new BadBlock("a block has a code its table doesn't have");
        }
    }
}

/// <summary>bzip2's CRC: CRC-32 with the polynomial 0x04C11DB7, most significant bit first.</summary>
internal static class Bzip2Crc
{
    public static readonly uint[] Table = Make();

    private static uint[] Make()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i << 24;
            for (var k = 0; k < 8; k++) c = (c & 0x80000000) != 0 ? (c << 1) ^ 0x04C11DB7 : c << 1;
            table[i] = c;
        }
        return table;
    }

    /// <summary>The stream's CRC, from its blocks' CRCs in order.</summary>
    public static uint Combine(uint combined, uint block) => ((combined << 1) | (combined >> 31)) ^ block;
}
