using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Strongthium.MusicId.Fingerprints;

/// <summary>
/// AcoustID's way of matching fingerprints, written to give the same terms and the same scores as AcoustID's own
/// server does (its PostgreSQL functions <c>acoustid_extract_query</c> and <c>acoustid_compare2</c>), so a fingerprint
/// from <c>fpcalc</c> is judged here as AcoustID judges it. That includes their quirks, noted where they are.
/// </summary>
public static class Matching
{
    /// <summary>The value Chromaprint gives silence. It says nothing about a song, so it never becomes a term.</summary>
    public const uint Silence = 627964279;

    /// <summary>Terms start this many values in (10 s), so a song's opening, often silence or noise, is skipped.</summary>
    public const int QueryStart = 80;

    /// <summary>At most this many terms per fingerprint.</summary>
    public const int QuerySize = 120;

    /// <summary>A term is a value's top 28 bits.</summary>
    public const uint TermMask = 0xFFFFFFF0;

    /// <summary>How far apart, in values (about 10 s), two fingerprints may be aligned when scored in a lookup.</summary>
    public const int MaxOffset = 80;

    private const int MatchBits = 14;
    private const int MatchKeys = 1 << MatchBits;

    /// <summary>
    /// The index terms of a fingerprint: up to 120 distinct values cut to their top 28 bits, skipping silence, from
    /// value 80 on, or from earlier when the fingerprint is too short to give 120 from there. Both a stored fingerprint
    /// and a query are cut to terms this way.
    /// </summary>
    public static uint[] ExtractQuery(ReadOnlySpan<uint> values)
    {
        var clean = 0;
        foreach (var value in values)
            if (value != Silence) clean++;
        if (clean == 0) return [];

        // As AcoustID does: the start is worked out from the number of values that aren't silence, but counted over
        // all of them.
        Span<uint> terms = stackalloc uint[QuerySize];
        var count = 0;
        for (var i = Math.Max(0, Math.Min(clean - QuerySize, QueryStart)); i < values.Length && count < QuerySize; i++)
        {
            if (values[i] == Silence) continue;
            var term = values[i] & TermMask;
            if (terms[..count].Contains(term)) continue;
            terms[count++] = term;
        }
        return terms[..count].ToArray();
    }

    /// <summary>
    /// How alike two fingerprints are, from 0 to 1, as AcoustID scores them:
    /// <list type="number">
    /// <item>align them: each value's top 14 bits votes for the offset between where it last appears in each, within
    /// <paramref name="maxOffset"/> (0: any), and the offset with the most votes wins;</item>
    /// <item>over the overlap, count the bits that differ, and score 1 − 2 × the share that differ (0 when half do, as
    /// for unrelated sounds), scaled down when the overlap is shorter than the shorter fingerprint;</item>
    /// <item>score 0 when the best offset has fewer votes than 2% of the distinct 14-bit keys, and lower the score of
    /// a fingerprint with few distinct values (a drone, a click track), which would otherwise match too easily.</item>
    /// </list>
    /// </summary>
    public static float Compare(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int maxOffset = MaxOffset)
    {
        if (a.IsEmpty || b.IsEmpty) return 0;
        var aSize = a.Length;
        var bSize = b.Length;

        // AcoustID keeps both offset tables in one buffer of 16-bit numbers, and later reuses its first bytes to mark
        // the keys it has seen. Kept the same, so the one key that isn't cleared before that (16383) counts as it does
        // there.
        var offsets = ArrayPool<ushort>.Shared.Rent(2 * MatchKeys);
        var counts = ArrayPool<ushort>.Shared.Rent(aSize + bSize + 1);
        try
        {
            var all = offsets.AsSpan(0, 2 * MatchKeys);
            all.Clear();
            counts.AsSpan(0, aSize + bSize + 1).Clear();
            var aOffsets = all[..MatchKeys];
            var bOffsets = all[MatchKeys..];
            for (var i = 0; i < aSize; i++) aOffsets[Key(a[i])] = (ushort)i;
            for (var i = 0; i < bSize; i++) bOffsets[Key(b[i])] = (ushort)i;

            // An offset of 0 means "not there", so a key seen only at the start doesn't vote, and the last key is never
            // looked at: both as in AcoustID.
            int topCount = 0, topOffset = 0;
            for (var key = 0; key < MatchKeys - 1; key++)
            {
                if (aOffsets[key] == 0 || bOffsets[key] == 0) continue;
                var offset = aOffsets[key] - bOffsets[key];
                if (maxOffset != 0 && (offset < -maxOffset || offset > maxOffset)) continue;
                offset += bSize;
                var votes = ++counts[offset];
                if (votes > topCount)
                {
                    topCount = votes;
                    topOffset = offset;
                }
            }
            topOffset -= bSize;

            var minSize = Math.Min(aSize, bSize) & ~1;
            if (topOffset < 0)
            {
                b = b[Math.Min(-topOffset, bSize)..];
                bSize = Math.Max(0, bSize + topOffset);
            }
            else
            {
                a = a[Math.Min(topOffset, aSize)..];
                aSize = Math.Max(0, aSize - topOffset);
            }

            var size = Math.Min(aSize, bSize) / 2;
            if (size == 0 || minSize == 0) return 0;

            var seen = MemoryMarshal.AsBytes(all);
            var aUnique = Distinct(a, seen);
            var bUnique = Distinct(b, seen);
            var diversity = (float)Math.Min(
                Math.Min(1.0, (float)(aUnique + 10) / aSize + 0.5),
                Math.Min(1.0, (float)(bUnique + 10) / bSize + 0.5));

            if (topCount < Math.Max(aUnique, bUnique) * 0.02) return 0;

            // Pairs of values, as AcoustID counts them: a last odd value is left out.
            var aPairs = MemoryMarshal.Cast<uint, ulong>(a[..(size * 2)]);
            var bPairs = MemoryMarshal.Cast<uint, ulong>(b[..(size * 2)]);
            var bitError = 0;
            for (var i = 0; i < size; i++) bitError += BitOperations.PopCount(aPairs[i] ^ bPairs[i]);

            var score = (float)(size * 2.0 / minSize * (1.0 - 2.0 * (float)bitError / (64 * size)));
            if (score < 0) score = 0;
            if (diversity < 1.0) score = (float)Math.Pow(score, 8.0 - 7.0 * diversity);
            return score;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(offsets);
            ArrayPool<ushort>.Shared.Return(counts);
        }
    }

    private static int Key(uint value) => (int)(value >> (32 - MatchBits));

    /// <summary>The number of distinct 14-bit keys, marked in <paramref name="seen"/>, whose first 16383 bytes are
    /// cleared first: not the last one, as in AcoustID.</summary>
    private static int Distinct(ReadOnlySpan<uint> values, Span<byte> seen)
    {
        seen[..(MatchKeys - 1)].Clear();
        var count = 0;
        foreach (var value in values)
        {
            var key = Key(value);
            if (seen[key] != 0) continue;
            seen[key] = 1;
            count++;
        }
        return count;
    }
}
