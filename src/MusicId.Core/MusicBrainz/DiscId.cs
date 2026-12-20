using System.Security.Cryptography;
using System.Text;

namespace Strongthium.MusicId.MusicBrainz;

/// <summary>A MusicBrainz disc ID as three numbers, in the order of its 20 bytes, for sorting and finding.</summary>
public readonly record struct DiscKey(ulong Hi, ulong Mid, uint Lo)
{
    public bool IsEmpty => Hi == 0 && Mid == 0 && Lo == 0;
}

/// <summary>
/// A CD's table of contents, as MusicBrainz counts it: the first and last audio track, the lead-out, and where each
/// track starts, in sectors (75 a second) with the 150 of the lead-in counted (the first track usually starts at 150).
/// A data track at the end of an Enhanced CD isn't in it: the lead-out is where that session's audio ends.
/// </summary>
public sealed record Toc(int First, int Last, int Leadout, int[] Offsets)
{
    /// <summary>A disc's sectors a second.</summary>
    public const int SectorsPerSecond = 75;

    /// <summary>The most a lead-out can be: 100 minutes, more than any CD holds.</summary>
    public const int MaxLeadout = 100 * 60 * SectorsPerSecond + 150;

    public int Count => Last - First + 1;

    /// <summary>Each track's length in milliseconds, to the next track's start, or the lead-out for the last.</summary>
    public long[] Lengths()
    {
        var lengths = new long[Offsets.Length];
        for (var i = 0; i < Offsets.Length; i++)
            lengths[i] = ((i + 1 < Offsets.Length ? Offsets[i + 1] : Leadout) - Offsets[i]) * 1000L / SectorsPerSecond;
        return lengths;
    }

    /// <summary>Says why <paramref name="numbers"/> (first, last, lead-out, then each track's start) isn't a table of
    /// contents, or gives it.</summary>
    public static string? TryRead(IReadOnlyList<long> numbers, out Toc? toc)
    {
        toc = null;
        if (numbers.Count < 4) return "toc is the first track, the last, the lead-out and each track's start, in sectors: at least 4 numbers";
        var first = numbers[0];
        var last = numbers[1];
        if (first is < 1 or > 99 || last < first || last > 99) return "toc's first two numbers are the first and last track, from 1 to 99";
        if (numbers.Count != last - first + 4) return $"toc has tracks {first} to {last}, so it needs {last - first + 4} numbers: first, last, lead-out and {last - first + 1} starts";
        var leadout = numbers[2];
        var offsets = new int[last - first + 1];
        long before = -1;
        for (var i = 0; i < offsets.Length; i++)
        {
            var start = numbers[i + 3];
            if (start < 0 || start <= before) return "toc's track starts go up, from 0";
            offsets[i] = (int)Math.Min(start, int.MaxValue);
            before = start;
        }
        if (leadout <= before || leadout > MaxLeadout) return $"toc's lead-out comes after the last track's start, and is at most {MaxLeadout:N0} sectors (100 minutes)";
        toc = new Toc((int)first, (int)last, (int)leadout, offsets);
        return null;
    }
}

/// <summary>
/// MusicBrainz disc IDs: the SHA-1 of a table of contents written out in hex, in base64 with <c>.</c>, <c>_</c> and
/// <c>-</c> for <c>+</c>, <c>/</c> and <c>=</c>, 28 characters.
/// </summary>
public static class DiscId
{
    public const int Length = 28;

    /// <summary>The disc ID of a table of contents: the first and last track as two hex digits, then the lead-out and 99
    /// track starts as eight (0 for tracks that aren't there).</summary>
    public static string Of(Toc toc)
    {
        var text = new StringBuilder(2 + 2 + 8 * 100);
        text.Append(toc.First.ToString("X2")).Append(toc.Last.ToString("X2")).Append(toc.Leadout.ToString("X8"));
        for (var track = 1; track <= 99; track++)
        {
            var at = track - toc.First;
            text.Append((at >= 0 && at < toc.Offsets.Length ? toc.Offsets[at] : 0).ToString("X8"));
        }
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(text.ToString()));
        return Convert.ToBase64String(hash).Replace('+', '.').Replace('/', '_').Replace('=', '-');
    }

    /// <summary>Reads a disc ID, as text or as the bytes of MusicBrainz's dump.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out DiscKey key)
    {
        key = default;
        if (text.Length != Length || text[^1] != '-') return false;
        Span<char> base64 = stackalloc char[Length];
        for (var i = 0; i < Length; i++)
        {
            var c = text[i];
            base64[i] = c switch
            {
                '.' => '+',
                '_' => '/',
                '-' => '=',
                >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' => c,
                _ => '\0',
            };
            if (base64[i] == '\0') return false;
        }
        Span<byte> bytes = stackalloc byte[21];
        if (!Convert.TryFromBase64Chars(base64, bytes, out var written) || written != 20) return false;
        key = new DiscKey(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]));
        return !key.IsEmpty;
    }

    public static bool TryParse(ReadOnlySpan<byte> ascii, out DiscKey key)
    {
        key = default;
        if (ascii.Length != Length) return false;
        Span<char> text = stackalloc char[Length];
        for (var i = 0; i < Length; i++) text[i] = (char)ascii[i];
        return TryParse(text, out key);
    }

    /// <summary>The disc ID's text again.</summary>
    public static string Text(DiscKey key)
    {
        Span<byte> bytes = stackalloc byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes, key.Hi);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], key.Mid);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes[16..], key.Lo);
        return Convert.ToBase64String(bytes).Replace('+', '.').Replace('/', '_').Replace('=', '-');
    }
}
