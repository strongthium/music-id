namespace Strongthium.MusicId.Fingerprints;

/// <summary>
/// Fingerprints held as they are, in memory, with a plain term index. Exact and simple rather than small: for tests,
/// and as the reference a compact store's answers are compared with.
/// </summary>
public sealed class MemoryFingerprintIndex : IFingerprintIndex
{
    private readonly List<(int Track, int Seconds, uint[] Values)> docs = [];
    private readonly Dictionary<uint, List<int>> postings = [];

    public int Count => docs.Count;

    /// <summary>Adds a fingerprint and returns its doc.</summary>
    public int Add(int track, int seconds, uint[] values)
    {
        var doc = docs.Count;
        docs.Add((track, seconds, values));
        foreach (var term in Matching.ExtractQuery(values))
        {
            if (!postings.TryGetValue(term, out var list)) postings[term] = list = [];
            list.Add(doc);
        }
        return doc;
    }

    public IReadOnlyList<IndexHit> Search(ReadOnlySpan<uint> terms, int limit)
    {
        var counts = new Dictionary<int, int>();
        foreach (var term in terms)
        {
            if (!postings.TryGetValue(term, out var list)) continue;
            foreach (var doc in list) counts[doc] = counts.GetValueOrDefault(doc) + 1;
        }
        return counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Take(limit)
            .Select(pair => new IndexHit(pair.Key, pair.Value))
            .ToList();
    }

    public int Seconds(int doc) => docs[doc].Seconds;

    public int Track(int doc) => docs[doc].Track;

    public uint[] Values(int doc) => docs[doc].Values;
}
