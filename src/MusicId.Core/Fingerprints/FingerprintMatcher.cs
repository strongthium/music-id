namespace Strongthium.MusicId.Fingerprints;

/// <summary>A stored fingerprint that shares terms with a query, and how many.</summary>
public readonly record struct IndexHit(int Doc, int Hits);

/// <summary>
/// The stored fingerprints, as the matcher needs them. Each is a doc, numbered from 0, belonging to one AcoustID track.
/// The AcoustID store implements it over its own files; <see cref="MemoryFingerprintIndex"/> is the plain version,
/// for tests and as the reference that store's answers are checked against.
/// </summary>
public interface IFingerprintIndex
{
    /// <summary>The docs that share the most of these terms (from <see cref="Matching.ExtractQuery"/>), most first,
    /// at most <paramref name="limit"/>. Docs with the same count come in doc order.</summary>
    IReadOnlyList<IndexHit> Search(ReadOnlySpan<uint> terms, int limit);

    /// <summary>The length of the sound the doc was made from, in whole seconds, as AcoustID records it.</summary>
    int Seconds(int doc);

    /// <summary>The AcoustID track the doc belongs to now, after merges.</summary>
    int Track(int doc);

    /// <summary>The doc's values, every one, as Chromaprint made them.</summary>
    uint[] Values(int doc);
}

/// <summary>A track a query matched, with the score of its best fingerprint.</summary>
public readonly record struct FingerprintMatch(int Track, int Doc, float Score);

/// <summary>
/// A fingerprint lookup, done as AcoustID does it: the index finds the fingerprints sharing the most terms; those of
/// the right length are scored against the query; each track keeps its best score; the best tracks come first.
/// </summary>
public static class FingerprintMatcher
{
    /// <summary>How many fingerprints the index offers for scoring.</summary>
    public const int Candidates = 20;

    /// <summary>A candidate needs at least this share of the best candidate's shared terms.</summary>
    public const double CandidateShare = 0.1;

    /// <summary>A score has to be above this to count as a match.</summary>
    public const float MinScore = 0.4f;

    /// <summary>How far a fingerprint's length may be from the query's, in seconds: by default, and at most.</summary>
    public const int DurationDifference = 7, MaxDurationDifference = 30;

    public const int MaxResults = 10;

    /// <summary>
    /// The tracks matching a fingerprint, best first, at most <paramref name="limit"/>. <paramref name="duration"/> is
    /// the sound's length in seconds; 0 when unknown, which skips the length check.
    /// </summary>
    public static IReadOnlyList<FingerprintMatch> Match(IFingerprintIndex index, ReadOnlySpan<uint> values, int duration,
        int limit = MaxResults, int durationDifference = DurationDifference)
    {
        limit = Math.Clamp(limit, 1, MaxResults);
        durationDifference = Math.Clamp(durationDifference, 0, MaxDurationDifference);
        var terms = Matching.ExtractQuery(values);
        if (terms.Length == 0) return [];

        var hits = index.Search(terms, Candidates);
        if (hits.Count == 0) return [];
        var least = hits[0].Hits * CandidateShare;

        var best = new Dictionary<int, FingerprintMatch>();
        foreach (var hit in hits)
        {
            if (hit.Hits < least) continue;
            if (duration > 0 && Math.Abs(index.Seconds(hit.Doc) - duration) > durationDifference) continue;
            var score = Matching.Compare(index.Values(hit.Doc), values);
            if (score <= MinScore) continue;
            var track = index.Track(hit.Doc);
            if (!best.TryGetValue(track, out var kept) || score > kept.Score)
                best[track] = new FingerprintMatch(track, hit.Doc, score);
        }

        return best.Values
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Track)
            .Take(limit)
            .ToList();
    }
}
