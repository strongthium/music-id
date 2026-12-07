namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Chromaprint's compressed fingerprint, the string <c>fpcalc</c> prints and AcoustID's API takes: URL-safe base64,
/// without padding, of one byte naming the algorithm, three bytes (big-endian) giving the number of values, and then
/// the values. Each value is XORed with the one before it, and the positions of its set bits are written as gaps
/// between them: 3 bits each, 0 ending a value and 7 meaning "add the next 5-bit number" (written after all the 3-bit
/// numbers). Both bit streams are packed from the low bit of each byte.
/// </summary>
public static class Chromaprint
{
    /// <summary>The algorithm AcoustID indexes: Chromaprint's default, numbered 1 in the header.</summary>
    public const int DefaultAlgorithm = 1;

    /// <summary>Reads a compressed fingerprint. Throws <see cref="FormatException"/> when it isn't one.</summary>
    public static uint[] Decode(string text, out int algorithm) =>
        TryDecode(text, out var values, out algorithm, out var problem) ? values : throw new FormatException(problem);

    public static uint[] Decode(ReadOnlySpan<byte> data, out int algorithm) =>
        TryDecode(data, out var values, out algorithm, out var problem) ? values : throw new FormatException(problem);

    /// <summary>
    /// Reads a compressed fingerprint, or says in <paramref name="problem"/> why it isn't one. Takes URL-safe or standard
    /// base64, with or without padding, as clients send either.
    /// </summary>
    public static bool TryDecode(string text, out uint[] values, out int algorithm, out string problem)
    {
        values = [];
        algorithm = 0;
        if (!TryFromBase64(text, out var bytes))
        {
            problem = "The fingerprint isn't base64.";
            return false;
        }
        return TryDecode(bytes, out values, out algorithm, out problem);
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out uint[] values, out int algorithm, out string problem)
    {
        values = [];
        algorithm = 0;
        if (data.Length < 4)
        {
            problem = "The fingerprint is too short to be one.";
            return false;
        }
        algorithm = data[0];
        int count = (data[1] << 16) | (data[2] << 8) | data[3];
        // Every value takes at least one 3-bit number, so a count the data can't hold is refused before anything is
        // set aside for it.
        if (count > (data.Length - 4) * 8L / 3)
        {
            problem = $"The fingerprint ends before its {count:N0} values do.";
            return false;
        }
        if (count == 0)
        {
            problem = "";
            return true;
        }

        // The 3-bit numbers run until the count-th zero; the 5-bit ones start at the next whole byte.
        var normal = new BitReader(data[4..]);
        int zeros = 0, normals = 0;
        while (zeros < count)
        {
            if (!normal.TryRead(3, out var n))
            {
                problem = $"The fingerprint ends before its {count:N0} values do.";
                return false;
            }
            normals++;
            if (n == 0) zeros++;
        }
        var exceptions = new BitReader(data[(4 + (normals * 3 + 7) / 8)..]);
        normal = new BitReader(data[4..]);

        var result = new uint[count];
        uint value = 0;
        int bit = 0, index = 0;
        for (int i = 0; i < normals; i++)
        {
            normal.TryRead(3, out var n);
            if (n == 0)
            {
                result[index++] = value;
                bit = 0;
                continue;
            }
            if (n == 7)
            {
                if (!exceptions.TryRead(5, out var more))
                {
                    problem = "The fingerprint ends before its long gaps do.";
                    return false;
                }
                n += more;
            }
            bit += (int)n;
            if (bit > 32)
            {
                problem = "The fingerprint has a bit past the 32nd.";
                return false;
            }
            value ^= 1u << (bit - 1);
        }
        values = result;
        problem = "";
        return true;
    }

    /// <summary>Writes a fingerprint as <c>fpcalc</c> does.</summary>
    public static string Encode(ReadOnlySpan<uint> values, int algorithm = DefaultAlgorithm) =>
        Convert.ToBase64String(Compress(values, algorithm)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The compressed bytes, before base64.</summary>
    public static byte[] Compress(ReadOnlySpan<uint> values, int algorithm = DefaultAlgorithm)
    {
        if (values.Length > 0xFFFFFF) throw new ArgumentException("A fingerprint holds at most 16,777,215 values.", nameof(values));
        var normal = new BitWriter();
        var exceptions = new BitWriter();
        uint previous = 0;
        foreach (var v in values)
        {
            uint x = v ^ previous;
            previous = v;
            int last = 0;
            for (int bit = 1; x != 0; bit++, x >>= 1)
            {
                if ((x & 1) == 0) continue;
                int gap = bit - last;
                last = bit;
                if (gap >= 7)
                {
                    normal.Write(7, 3);
                    exceptions.Write((uint)(gap - 7), 5);
                }
                else normal.Write((uint)gap, 3);
            }
            normal.Write(0, 3);
        }
        var bytes = new List<byte>(4 + normal.Bytes.Count + exceptions.Bytes.Count)
        {
            (byte)algorithm, (byte)(values.Length >> 16), (byte)(values.Length >> 8), (byte)values.Length,
        };
        bytes.AddRange(normal.Bytes);
        bytes.AddRange(exceptions.Bytes);
        return bytes.ToArray();
    }

    static bool TryFromBase64(string text, out byte[] bytes)
    {
        bytes = [];
        text = text.Trim().Replace('-', '+').Replace('_', '/');
        switch (text.Length % 4)
        {
            case 2: text += "=="; break;
            case 3: text += "="; break;
            case 1: return false;
        }
        try
        {
            bytes = Convert.FromBase64String(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    ref struct BitReader(ReadOnlySpan<byte> data)
    {
        readonly ReadOnlySpan<byte> data = data;
        long position;

        public bool TryRead(int bits, out uint value)
        {
            value = 0;
            if (position + bits > data.Length * 8L) return false;
            for (int i = 0; i < bits; i++, position++)
                value |= (uint)((data[(int)(position >> 3)] >> (int)(position & 7)) & 1) << i;
            return true;
        }
    }

    sealed class BitWriter
    {
        public List<byte> Bytes { get; } = [];
        int used = 8;

        public void Write(uint value, int bits)
        {
            for (int i = 0; i < bits; i++)
            {
                if (used == 8) { Bytes.Add(0); used = 0; }
                Bytes[^1] |= (byte)(((value >> i) & 1) << used++);
            }
        }
    }
}
