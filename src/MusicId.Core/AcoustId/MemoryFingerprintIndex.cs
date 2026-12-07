namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Fingerprints held as they are, in memory, with a plain term index: exact and simple rather than small. It's the
/// reference <see cref="AcoustIdStore"/>'s answers are tested against, and stands in for it in tests.
/// </summary>
public sealed class MemoryFingerprintIndex : IFingerprintIndex
{
    readonly List<(int Track, int Length, int FingerprintId, uint[] Values)> docs = [];
    readonly Dictionary<uint, List<int>> postings = [];

    public int Docs => docs.Count;

    /// <summary>Adds a fingerprint and returns its doc. Without a fingerprint id, the doc's number + 1 stands in.</summary>
    public int Add(int track, int length, uint[] values, int? fingerprintId = null)
    {
        int doc = docs.Count;
        docs.Add((track, length, fingerprintId ?? doc + 1, values));
        foreach (var term in Matching.ExtractQuery(values))
        {
            if (!postings.TryGetValue(term, out var list)) postings[term] = list = [];
            list.Add(doc);
        }
        return doc;
    }

    public void CountHits(ReadOnlySpan<uint> terms, Dictionary<int, int> hits)
    {
        foreach (var term in terms)
        {
            if (!postings.TryGetValue(term, out var list)) continue;
            foreach (var doc in list) hits[doc] = hits.GetValueOrDefault(doc) + 1;
        }
    }

    public int FingerprintId(int doc) => docs[doc].FingerprintId;

    public int Length(int doc) => docs[doc].Length;

    public int Track(int doc) => docs[doc].Track;

    public int Count(int doc) => docs[doc].Values.Length;

    public void Read(int doc, Span<uint> values) => docs[doc].Values.CopyTo(values);
}
