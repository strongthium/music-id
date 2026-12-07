namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Stored fingerprints as a search needs them. Each is a doc, numbered from 0, and belongs to one AcoustID track.
/// <see cref="AcoustIdStore"/> implements it over the index and the archive; <see cref="MemoryFingerprintIndex"/> is the
/// plain version that the store's answers are checked against.
/// </summary>
public interface IFingerprintIndex
{
    /// <summary>Adds to <paramref name="hits"/>, for every doc that has any of these terms (from
    /// <see cref="Matching.ExtractQuery(ReadOnlySpan{uint})"/>), how many of them it has.</summary>
    void CountHits(ReadOnlySpan<uint> terms, Dictionary<int, int> hits);

    /// <summary>AcoustID's own id of the doc's fingerprint, which orders equal counts and equal scores.</summary>
    int FingerprintId(int doc);

    /// <summary>The length of the song the doc was made from, in whole seconds, as AcoustID records it.</summary>
    int Length(int doc);

    /// <summary>The track the doc belongs to, after merges. Docs of one track answer as one.</summary>
    int Track(int doc);

    /// <summary>How many values the doc has.</summary>
    int Count(int doc);

    /// <summary>Reads the doc's values, all <see cref="Count"/> of them.</summary>
    void Read(int doc, Span<uint> values);
}

/// <summary>A track a query matched, through its best fingerprint.</summary>
public readonly record struct FingerprintMatch(int Track, int Doc, int FingerprintId, float Score);

/// <summary>
/// The one fingerprint search, done as AcoustID's server does it (acoustid-server, <c>fingerprint.py</c>):
/// <list type="number">
/// <item>the index counts each doc's shared query terms, and sorts by count, most first, equal counts by fingerprint
/// id;</item>
/// <item>candidates need more than 10% of the top count, and the first 20 of those are kept;</item>
/// <item>when the song's length is known, candidates more than 7 seconds off it (up to 30 when asked) are left out;
/// </item>
/// <item>each is scored in full (<see cref="Matching.Compare"/>), and scores above 0.4 count;</item>
/// <item>best score first, equal scores by fingerprint id; each track answers once, with its best fingerprint; at
/// most 10.</item>
/// </list>
/// </summary>
public static class FingerprintMatcher
{
    /// <summary>The most candidates scored in full.</summary>
    public const int MaxCandidates = 20;

    /// <summary>A candidate needs more than this share, in percent, of the top candidate's shared terms.</summary>
    public const int MinCandidatePercent = 10;

    /// <summary>Only scores above this are matches.</summary>
    public const float MinScore = 0.4f;

    /// <summary>How far, in seconds, a fingerprint's song length may be from the asked duration: by default, and at
    /// most.</summary>
    public const int LengthDifference = 7, MaxLengthDifference = 30;

    /// <summary>The most tracks a search answers with.</summary>
    public const int MaxResults = 10;

    [ThreadStatic] static Dictionary<int, int>? hitsScratch;
    [ThreadStatic] static uint[]? valuesScratch;
    [ThreadStatic] static int[]? countsScratch;

    /// <summary>
    /// The tracks matching a fingerprint, best first. <paramref name="duration"/> is the song's length in seconds, or
    /// null when it isn't known, which skips the length check. <paramref name="limit"/> is kept to 1–10 and
    /// <paramref name="lengthDifference"/> to 0–30.
    /// </summary>
    public static List<FingerprintMatch> Match(IFingerprintIndex index, ReadOnlySpan<uint> query, int? duration,
        int limit = MaxResults, int lengthDifference = LengthDifference)
    {
        limit = Math.Clamp(limit, 1, MaxResults);
        lengthDifference = Math.Clamp(lengthDifference, 0, MaxLengthDifference);
        var results = new List<FingerprintMatch>();

        Span<uint> terms = stackalloc uint[Matching.QueryLength];
        int termCount = Matching.ExtractQuery(query, terms);
        if (termCount == 0) return results;

        var hits = hitsScratch ??= [];
        hits.Clear();
        index.CountHits(terms[..termCount], hits);
        if (hits.Count == 0) return results;

        // Only those that can be among the best MaxCandidates are sorted, which needs their ids: every one counting at least
        // as many terms as the MaxCandidates-th best. The order of those, and so the result, is the same as sorting them all.
        int least = int.MinValue;
        if (hits.Count > MaxCandidates)
        {
            var counts = countsScratch is { } c && c.Length >= hits.Count ? c : countsScratch = new int[Math.Max(hits.Count, 1024)];
            int n = 0;
            foreach (var count in hits.Values) counts[n++] = count;
            var span = counts.AsSpan(0, n);
            span.Sort();
            least = span[n - MaxCandidates];
        }
        var counted = new List<(int Doc, int Count, int FingerprintId)>(Math.Min(hits.Count, 4 * MaxCandidates));
        foreach (var (doc, count) in hits)
            if (count >= least) counted.Add((doc, count, index.FingerprintId(doc)));
        counted.Sort((a, b) => a.Count != b.Count ? b.Count.CompareTo(a.Count) : a.FingerprintId.CompareTo(b.FingerprintId));
        hits.Clear();

        // As acoustid-server: min_score = top * 10 / 100, and a candidate counts when its count is above it.
        double floor = counted[0].Count * MinCandidatePercent / 100.0;
        var scored = new List<FingerprintMatch>(MaxCandidates);
        var values = valuesScratch ??= new uint[4096];
        for (int i = 0; i < counted.Count && i < MaxCandidates; i++)
        {
            var (doc, count, fingerprintId) = counted[i];
            if (count <= floor) break;   // sorted, so none after it count either
            if (duration is int seconds && Math.Abs(index.Length(doc) - seconds) > lengthDifference) continue;
            int length = index.Count(doc);
            if (values.Length < length) valuesScratch = values = new uint[length];
            var stored = values.AsSpan(0, length);
            index.Read(doc, stored);
            float score = Matching.Compare(stored, query);
            if (score > MinScore) scored.Add(new FingerprintMatch(index.Track(doc), doc, fingerprintId, score));
        }

        scored.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.FingerprintId.CompareTo(b.FingerprintId));
        var answered = new HashSet<int>();
        foreach (var match in scored)
        {
            if (!answered.Add(match.Track)) continue;
            results.Add(match);
            if (results.Count == limit) break;
        }
        return results;
    }
}
