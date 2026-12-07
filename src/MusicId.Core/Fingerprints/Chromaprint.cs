namespace Strongthium.MusicId.Fingerprints;

/// <summary>A fingerprint as Chromaprint makes it: the algorithm it was made with, and one 32-bit value for about every
/// eighth of a second of sound.</summary>
public sealed record ChromaprintFingerprint(int Algorithm, uint[] Values);

/// <summary>
/// Chromaprint's compressed fingerprint, the string <c>fpcalc</c> prints and AcoustID's API takes: URL-safe base64,
/// without padding, of
/// <list type="bullet">
/// <item>a header of 4 bytes: the algorithm, then the number of values (24 bits, most significant byte first);</item>
/// <item>for each value, XORed with the value before it, the gaps between its set bits, lowest first, each as 3 bits,
/// then a 0 to end the value. A gap of 7 or more is written as 7;</item>
/// <item>for each gap written as 7, the rest of the gap (gap − 7) as 5 bits.</item>
/// </list>
/// Both bit arrays are packed lowest bit first.
/// </summary>
public static class Chromaprint
{
    /// <summary>The algorithm <c>fpcalc</c> uses by default, and the only one AcoustID's data is made with.</summary>
    public const int DefaultAlgorithm = 1;

    private const int MaxNormal = 7;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>Reads a compressed fingerprint. Throws <see cref="FormatException"/> when it isn't one.</summary>
    public static ChromaprintFingerprint Decode(string text) =>
        TryDecode(text, out var fingerprint, out var problem) ? fingerprint : throw new FormatException(problem);

    public static bool TryDecode(string text, out ChromaprintFingerprint fingerprint, out string problem)
    {
        fingerprint = new ChromaprintFingerprint(0, []);
        if (!TryFromBase64(text.AsSpan().Trim(), out var data))
        {
            problem = "The fingerprint isn't base64.";
            return false;
        }
        return TryDecompress(data, out fingerprint, out problem);
    }

    public static bool TryDecompress(ReadOnlySpan<byte> data, out ChromaprintFingerprint fingerprint, out string problem)
    {
        fingerprint = new ChromaprintFingerprint(0, []);
        if (data.Length < 4)
        {
            problem = "The fingerprint is too short to have a header.";
            return false;
        }
        var algorithm = data[0];
        var count = data[1] << 16 | data[2] << 8 | data[3];
        if (count == 0)
        {
            fingerprint = new ChromaprintFingerprint(algorithm, []);
            problem = "";
            return true;
        }

        // The gaps: read 3 bits at a time until the count's last value has ended.
        var body = data[4..];
        var gaps = new List<int>(count * 12);
        var ended = 0;
        var exceptions = 0;
        var available = body.Length * 8 / 3;
        for (var i = 0; i < available && ended < count; i++)
        {
            var gap = ReadBits(body, i * 3, 3);
            gaps.Add(gap);
            if (gap == 0) ended++;
            else if (gap == MaxNormal) exceptions++;
        }
        if (ended < count)
        {
            problem = $"The fingerprint ends before its {count:N0} values do.";
            return false;
        }

        var extra = body[((gaps.Count * 3 + 7) / 8)..];
        if (extra.Length < (exceptions * 5 + 7) / 8)
        {
            problem = "The fingerprint ends before its long gaps do.";
            return false;
        }

        var values = new uint[count];
        var value = 0u;
        var bit = 0;
        var at = 0;
        var exception = 0;
        foreach (var normal in gaps)
        {
            if (normal == 0)
            {
                values[at] = at > 0 ? value ^ values[at - 1] : value;
                at++;
                value = 0;
                bit = 0;
                continue;
            }
            var gap = normal == MaxNormal ? normal + ReadBits(extra, exception++ * 5, 5) : normal;
            bit += gap;
            if (bit > 32)
            {
                problem = "The fingerprint has a value of more than 32 bits.";
                return false;
            }
            value |= 1u << (bit - 1);
        }

        fingerprint = new ChromaprintFingerprint(algorithm, values);
        problem = "";
        return true;
    }

    /// <summary>Writes a fingerprint as Chromaprint does, for tests and for handing fingerprints on.</summary>
    public static string Encode(ReadOnlySpan<uint> values, int algorithm = DefaultAlgorithm) => ToBase64(Compress(values, algorithm));

    public static byte[] Compress(ReadOnlySpan<uint> values, int algorithm = DefaultAlgorithm)
    {
        if (values.Length > 0xFFFFFF) throw new ArgumentException("A fingerprint holds at most 16,777,215 values.", nameof(values));
        var gaps = new List<int>(values.Length * 12);
        var extra = new List<int>();
        for (var i = 0; i < values.Length; i++)
        {
            var x = i > 0 ? values[i] ^ values[i - 1] : values[i];
            var last = 0;
            for (var bit = 1; x != 0; bit++, x >>= 1)
            {
                if ((x & 1) == 0) continue;
                var gap = bit - last;
                last = bit;
                if (gap >= MaxNormal)
                {
                    gaps.Add(MaxNormal);
                    extra.Add(gap - MaxNormal);
                }
                else gaps.Add(gap);
            }
            gaps.Add(0);
        }

        var normalBytes = (gaps.Count * 3 + 7) / 8;
        var output = new byte[4 + normalBytes + (extra.Count * 5 + 7) / 8];
        output[0] = (byte)algorithm;
        output[1] = (byte)(values.Length >> 16);
        output[2] = (byte)(values.Length >> 8);
        output[3] = (byte)values.Length;
        var body = output.AsSpan(4, normalBytes);
        for (var i = 0; i < gaps.Count; i++) WriteBits(body, i * 3, gaps[i]);
        var tail = output.AsSpan(4 + normalBytes);
        for (var i = 0; i < extra.Count; i++) WriteBits(tail, i * 5, extra[i]);
        return output;
    }

    private static int ReadBits(ReadOnlySpan<byte> data, int at, int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++, at++)
            if ((data[at >> 3] >> (at & 7) & 1) != 0) value |= 1 << i;
        return value;
    }

    private static void WriteBits(Span<byte> data, int at, int value)
    {
        for (; value != 0; value >>= 1, at++)
            if ((value & 1) != 0) data[at >> 3] |= (byte)(1 << (at & 7));
    }

    private static string ToBase64(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Base64 in either alphabet, with or without padding, as clients send it.</summary>
    private static bool TryFromBase64(ReadOnlySpan<char> text, out byte[] data)
    {
        text = text.TrimEnd('=');
        data = [];
        if (text.Length % 4 == 1) return false;
        var output = new byte[text.Length * 3 / 4];
        var buffer = 0;
        var bits = 0;
        var at = 0;
        foreach (var c in text)
        {
            int digit = c switch
            {
                '+' => 62,
                '/' => 63,
                _ => Alphabet.IndexOf(c),
            };
            if (digit < 0) return false;
            buffer = buffer << 6 | digit;
            bits += 6;
            if (bits >= 8)
            {
                bits -= 8;
                output[at++] = (byte)(buffer >> bits);
            }
        }
        data = output;
        return true;
    }
}
