using System.Buffers;
using System.Security.Cryptography;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Stores fingerprints in about 14 bits a value instead of 32, with nothing lost.
/// </summary>
/// <remarks>
/// Each Chromaprint value is 16 classifiers of 2 bits, and a classifier's level is well predicted by its own last two
/// levels. A range coder writes each level as two yes/no decisions, with probabilities from a fixed table of
/// 16 × 5 × 5 contexts (classifier, last level or none, the one before or none). The table was measured once on real
/// fingerprints and ships inside the program (<c>fingerprint-model.bin</c>), so every copy reads every other copy's
/// files. Changing it means a new data format.
/// </remarks>
public sealed class FingerprintCodec
{
    const int Contexts = 16 * 5 * 5;
    const int ProbabilityBits = 15;
    const int TableLength = Contexts * 3;

    // [context * 3] is the chance the high bit is 0; [context * 3 + 1 + high] the chance the low bit is 0 after it.
    readonly ushort[] table;

    FingerprintCodec(ushort[] table) => this.table = table;

    /// <summary>The codec every music-id uses.</summary>
    public static FingerprintCodec Default { get; } = LoadDefault();

    /// <summary>A short hash of the table, recorded with the data, so data written with another table is rebuilt.</summary>
    public string Id { get; private set; } = "";

    static FingerprintCodec LoadDefault()
    {
        using var stream = typeof(FingerprintCodec).Assembly.GetManifestResourceStream("fingerprint-model.bin")
            ?? throw new InvalidOperationException("fingerprint-model.bin is missing from the program.");
        var bytes = new byte[TableLength * 2];
        stream.ReadExactly(bytes);
        return FromBytes(bytes);
    }

    public static FingerprintCodec FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != TableLength * 2) throw new InvalidDataException("A fingerprint model has the wrong size.");
        var table = new ushort[TableLength];
        for (int i = 0; i < TableLength; i++)
        {
            table[i] = (ushort)(bytes[2 * i] | (bytes[2 * i + 1] << 8));
            if (table[i] is 0 or >= 1 << ProbabilityBits) throw new InvalidDataException("A fingerprint model is damaged.");
        }
        return new FingerprintCodec(table) { Id = Convert.ToHexStringLower(SHA256.HashData(bytes))[..16] };
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[TableLength * 2];
        for (int i = 0; i < TableLength; i++) { bytes[2 * i] = (byte)table[i]; bytes[2 * i + 1] = (byte)(table[i] >> 8); }
        return bytes;
    }

    /// <summary>Measures a table from sample fingerprints.</summary>
    public static FingerprintCodec Train(IEnumerable<uint[]> fingerprints)
    {
        var zeros = new long[TableLength];
        var ones = new long[TableLength];
        foreach (var f in fingerprints)
            for (int t = 0; t < f.Length; t++)
                for (int k = 15; k >= 0; k--)
                {
                    int context = Context(k, t > 0 ? f[t - 1] : 0, t > 1 ? f[t - 2] : 0, t) * 3;
                    int level = (int)(f[t] >> (2 * k)) & 3, high = level >> 1;
                    (high == 0 ? zeros : ones)[context]++;
                    ((level & 1) == 0 ? zeros : ones)[context + 1 + high]++;
                }
        var table = new ushort[TableLength];
        for (int i = 0; i < TableLength; i++)
        {
            double z = zeros[i] + 0.5, o = ones[i] + 0.5;
            table[i] = (ushort)Math.Clamp((int)Math.Round(z / (z + o) * (1 << ProbabilityBits)), 1, (1 << ProbabilityBits) - 1);
        }
        return FromBytes(new FingerprintCodec(table).ToBytes());
    }

    static int Context(int k, uint previous, uint beforeThat, int t)
    {
        int p1 = t > 0 ? (int)(previous >> (2 * k)) & 3 : 4;
        int p2 = t > 1 ? (int)(beforeThat >> (2 * k)) & 3 : 4;
        return (k * 5 + p1) * 5 + p2;
    }

    /// <summary>Encodes the values, appending the bytes to <paramref name="output"/>. Returns how many it wrote.</summary>
    public int Encode(ReadOnlySpan<uint> values, IBufferWriter<byte> output)
    {
        var encoder = new RangeEncoder(output);
        for (int t = 0; t < values.Length; t++)
        {
            uint previous = t > 0 ? values[t - 1] : 0, beforeThat = t > 1 ? values[t - 2] : 0, v = values[t];
            for (int k = 15; k >= 0; k--)
            {
                int context = Context(k, previous, beforeThat, t) * 3;
                int level = (int)(v >> (2 * k)) & 3, high = level >> 1;
                encoder.Bit(table[context], high);
                encoder.Bit(table[context + 1 + high], level & 1);
            }
        }
        return encoder.Finish();
    }

    public byte[] Encode(ReadOnlySpan<uint> values)
    {
        var buffer = new ArrayBufferWriter<byte>(values.Length * 2 + 16);
        Encode(values, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Decodes <paramref name="values"/>.Length values from <paramref name="data"/>.</summary>
    public void Decode(ReadOnlySpan<byte> data, Span<uint> values)
    {
        var decoder = new RangeDecoder(data);
        uint previous = 0, beforeThat = 0;
        for (int t = 0; t < values.Length; t++)
        {
            uint v = 0;
            for (int k = 15; k >= 0; k--)
            {
                int context = Context(k, previous, beforeThat, t) * 3;
                int high = decoder.Bit(table[context]);
                int low = decoder.Bit(table[context + 1 + high]);
                v |= (uint)((high << 1) | low) << (2 * k);
            }
            values[t] = v;
            beforeThat = previous;
            previous = v;
        }
    }

    public uint[] Decode(ReadOnlySpan<byte> data, int count)
    {
        var values = new uint[count];
        Decode(data, values);
        return values;
    }

    // A carry-propagating range coder (as in LZMA). The first byte it would write is always 0 and is left out, and so
    // are trailing zeros, which the decoder supplies itself.
    ref struct RangeEncoder(IBufferWriter<byte> output)
    {
        readonly IBufferWriter<byte> output = output;
        ulong low;
        uint range = 0xFFFFFFFF;
        byte cache;
        long cacheSize = 1;
        bool first = true;
        int written, zeros;

        public void Bit(ushort chanceOfZero, int bit)
        {
            uint bound = (range >> ProbabilityBits) * chanceOfZero;
            if (bit == 0) range = bound;
            else { low += bound; range -= bound; }
            while (range < 1u << 24) { range <<= 8; ShiftLow(); }
        }

        void ShiftLow()
        {
            if ((uint)low < 0xFF000000u || (low >> 32) != 0)
            {
                byte carry = (byte)(low >> 32);
                byte next = cache;
                do { Put((byte)(next + carry)); next = 0xFF; } while (--cacheSize != 0);
                cache = (byte)(low >> 24);
            }
            cacheSize++;
            low = (low & 0x00FFFFFF) << 8;
        }

        // Zeros are held back until a byte that isn't zero follows, so trailing ones are never written.
        void Put(byte b)
        {
            if (first) { first = false; return; }
            if (b == 0) { zeros++; return; }
            if (zeros > 0)
            {
                var span = output.GetSpan(zeros);
                span[..zeros].Clear();
                output.Advance(zeros);
                written += zeros;
                zeros = 0;
            }
            output.GetSpan(1)[0] = b;
            output.Advance(1);
            written++;
        }

        public int Finish()
        {
            for (int i = 0; i < 5; i++) ShiftLow();
            return written;
        }
    }

    ref struct RangeDecoder
    {
        readonly ReadOnlySpan<byte> data;
        int position;
        uint range, code;

        public RangeDecoder(ReadOnlySpan<byte> data)
        {
            this.data = data;
            range = 0xFFFFFFFF;
            for (int i = 0; i < 4; i++) code = (code << 8) | Next();
        }

        uint Next() => position < data.Length ? data[position++] : 0u;

        public int Bit(ushort chanceOfZero)
        {
            uint bound = (range >> ProbabilityBits) * chanceOfZero;
            int bit;
            if (code < bound) { range = bound; bit = 0; }
            else { code -= bound; range -= bound; bit = 1; }
            while (range < 1u << 24) { range <<= 8; code = (code << 8) | Next(); }
            return bit;
        }
    }
}
