using System.Numerics;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// How AcoustID chooses and scores fingerprints, written from the behaviour of its PostgreSQL functions
/// (<c>acoustid_extract_query</c> and <c>acoustid_compare2</c>) and the settings its server calls them with, so that a
/// fingerprint scores here exactly as it does at AcoustID. That includes their quirks, each noted where it happens:
/// changing any of them changes scores.
/// </summary>
public static class Matching
{
    /// <summary>The value Chromaprint gives silence. It is never a query term.</summary>
    public const uint Silence = 627964279;

    /// <summary>Query terms keep the top 28 bits of a value.</summary>
    public const uint TermMask = 0xFFFFFFF0;

    /// <summary>A query starts this many values in (about 10 seconds), when the fingerprint is long enough.</summary>
    public const int QueryStart = 80;

    /// <summary>The most terms a query has.</summary>
    public const int QueryLength = 120;

    /// <summary>AcoustID's server compares with alignments of up to 80 values either way.</summary>
    public const int MaxOffset = 80;

    /// <summary>Only matches scoring above this are answers.</summary>
    public const float MinScore = 0.4f;

    /// <summary>A fingerprint's song length may differ from the asked duration by this many seconds.</summary>
    public const int MaxLengthDifference = 7;

    /// <summary>The index's best candidates compared in full, at most.</summary>
    public const int MaxCandidates = 20;

    /// <summary>A candidate needs more than this share (in percent) of the best candidate's shared terms.</summary>
    public const int MinCandidatePercent = 10;

    /// <summary>
    /// The index terms of a fingerprint: up to 120 distinct masked values, skipping silence, starting 80 values in (or
    /// earlier when fewer than 200 values aren't silence).
    /// </summary>
    public static int ExtractQuery(ReadOnlySpan<uint> values, Span<uint> terms)
    {
        int clean = 0;
        foreach (var v in values) if (v != Silence) clean++;
        if (clean == 0) return 0;

        int count = 0;
        // The start counts every value, silence included, though the amount it moves back by counts only the rest.
        for (int i = Math.Max(0, Math.Min(clean - QueryLength, QueryStart)); i < values.Length && count < QueryLength; i++)
        {
            if (values[i] == Silence) continue;
            uint term = values[i] & TermMask;
            if (terms[..count].Contains(term)) continue;
            terms[count++] = term;
        }
        return count;
    }

    public static uint[] ExtractQuery(ReadOnlySpan<uint> values)
    {
        Span<uint> terms = stackalloc uint[QueryLength];
        return terms[..ExtractQuery(values, terms)].ToArray();
    }

    // Scratch space for Compare, one set per thread.
    [ThreadStatic] static ushort[]? lastA, lastB, counts;
    [ThreadStatic] static byte[]? seen;

    const int KeyBits = 14, Keys = 1 << KeyBits;

    static int Key(uint value) => (int)(value >> (32 - KeyBits));

    /// <summary>
    /// The similarity of two fingerprints from 0 to 1, as AcoustID scores a stored fingerprint
    /// (<paramref name="a"/>) against a query (<paramref name="b"/>).
    /// </summary>
    /// <remarks>
    /// It finds the alignment where most values agree on their top 14 bits, then counts the differing bits over the
    /// whole overlap, scaled by how much of the shorter fingerprint overlaps. Fingerprints with few distinct values
    /// (silence, noise) are scored down.
    /// </remarks>
    public static float Compare(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int maxOffset = MaxOffset)
    {
        if (a.IsEmpty || b.IsEmpty) return 0;
        var posA = lastA ??= new ushort[Keys];
        var posB = lastB ??= new ushort[Keys];
        var flags = seen ??= new byte[Keys];
        int countsLength = a.Length + b.Length + 1;
        if (counts is null || counts.Length < countsLength) counts = new ushort[Math.Max(countsLength, 4096)];
        var tally = counts.AsSpan(0, countsLength);
        Array.Clear(posA);
        Array.Clear(posB);
        tally.Clear();

        // The last position of each 14-bit key, kept in 16 bits. Position 0 can't be told from "not there", so a key
        // whose last place is the first value is left out.
        for (int i = 0; i < a.Length; i++) posA[Key(a[i])] = (ushort)i;
        for (int i = 0; i < b.Length; i++) posB[Key(b[i])] = (ushort)i;

        // The offset most keys agree on. The highest key (all 14 bits set) is never counted, and the first offset to
        // reach the top count keeps it.
        int top = 0, offset = 0;
        for (int key = 0; key < Keys - 1; key++)
        {
            if (posA[key] == 0 || posB[key] == 0) continue;
            int o = posA[key] - posB[key];
            if (maxOffset != 0 && (o < -maxOffset || o > maxOffset)) continue;
            o += b.Length;
            tally[o]++;
            if (tally[o] > top)
            {
                top = tally[o];
                offset = o;
            }
        }
        offset -= b.Length;

        // With no agreeing key the offset is minus b's length, which leaves nothing of b to compare: a score of 0.
        int minSize = Math.Min(a.Length, b.Length) & ~1;
        if (offset < 0) b = b[Math.Min(-offset, b.Length)..];
        else a = a[Math.Min(offset, a.Length)..];
        int pairs = Math.Min(a.Length, b.Length) / 2;
        if (pairs == 0 || minSize == 0) return 0;

        // Distinct 14-bit keys on each side. AcoustID clears all but the last of these flags before each count, and
        // the last one shares its memory with the high byte of a's position for key 8191: copy that.
        flags.AsSpan(0, Keys - 1).Clear();
        flags[Keys - 1] = (byte)(posA[(Keys - 1) / 2] >> 8);
        int uniqueA = 0;
        foreach (var v in a)
            if (flags[Key(v)] == 0) { uniqueA++; flags[Key(v)] = 1; }
        flags.AsSpan(0, Keys - 1).Clear();
        int uniqueB = 0;
        foreach (var v in b)
            if (flags[Key(v)] == 0) { uniqueB++; flags[Key(v)] = 1; }

        float diversity = (float)Math.Min(
            Math.Min(1.0, (float)(uniqueA + 10) / a.Length + 0.5),
            Math.Min(1.0, (float)(uniqueB + 10) / b.Length + 0.5));

        if (top < Math.Max(uniqueA, uniqueB) * 0.02) return 0;

        // Bit errors over whole pairs of values, so an odd last value is left out.
        int errors = 0;
        for (int i = 0; i < pairs * 2; i++) errors += BitOperations.PopCount(a[i] ^ b[i]);
        float score = (float)((pairs * 2.0 / minSize) * (1.0 - 2.0 * (float)errors / (64 * pairs)));
        if (score < 0) score = 0;
        if (diversity < 1.0) score = (float)Math.Pow(score, 8.0 - 7.0 * diversity);
        return score;
    }
}
