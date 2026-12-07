using System.Runtime.InteropServices;
using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>A fingerprint match: the AcoustID, its score, and the recordings it links to (most submitted first).</summary>
public sealed record FingerprintMatch(float Score, Guid AcoustId, int FingerprintId, IReadOnlyList<(Guid Mbid, int Submissions)> Recordings);

/// <summary>
/// The AcoustID index, memory-mapped, and the fingerprint search: the index's best candidates by shared query terms,
/// then a full comparison of each, as AcoustID searches (<see cref="Matching"/>).
/// </summary>
public sealed unsafe class AcoustIdStore : IDisposable
{
    readonly MappedArray<DocRecord> docs;
    readonly MappedArray<IndexTrack> tracks;
    readonly MappedArray<IndexLink> links;
    readonly MappedArray<long> directory;
    readonly MappedArray<byte> counts;
    readonly MappedArray<byte> terms;
    readonly ArchiveReader archive;
    int users = 1;

    public AcoustIdStore(string index, string archiveFolder)
    {
        Folder = index;
        Manifest = JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(Path.Combine(index, AcoustIdManifest.FileName)), AcoustIdReplay.Json.Options)
            ?? throw new InvalidDataException("The AcoustID index has no manifest.");
        var codec = FingerprintCodec.Default;
        if (Manifest.Format != AcoustIdManifest.CurrentFormat || Manifest.Codec != codec.Id)
            throw new InvalidDataException("The AcoustID index was built by a different version of music-id.");
        docs = new MappedArray<DocRecord>(Path.Combine(index, "docs.bin"));
        tracks = new MappedArray<IndexTrack>(Path.Combine(index, "tracks.bin"));
        links = new MappedArray<IndexLink>(Path.Combine(index, "links.bin"));
        directory = new MappedArray<long>(Path.Combine(index, "directory.bin"));
        counts = new MappedArray<byte>(Path.Combine(index, "counts.bin"));
        terms = new MappedArray<byte>(Path.Combine(index, "terms.bin"));
        if (docs.Length != Manifest.Docs || tracks.Length != Manifest.Tracks || links.Length != Manifest.Links
            || directory.Length != (IndexBuilder.Blocks + 1) * 2)
            throw new InvalidDataException("The AcoustID index's files don't match its manifest.");
        archive = new ArchiveReader(archiveFolder, codec);
    }

    public string Folder { get; }

    public AcoustIdManifest Manifest { get; }

    public long Docs => docs.Length;

    /// <summary>Bytes of the index's files, not counting the archive.</summary>
    public long Bytes => docs.Bytes + tracks.Bytes + links.Bytes + directory.Bytes + counts.Bytes + terms.Bytes;

    public bool TryAcquire()
    {
        while (true)
        {
            int now = Volatile.Read(ref users);
            if (now == 0) return false;
            if (Interlocked.CompareExchange(ref users, now + 1, now) == now) return true;
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref users) == 0) Close();
    }

    /// <summary>Whether the last user has let go and the files are closed.</summary>
    public bool Closed => Volatile.Read(ref users) == 0;

    public void Dispose() => Release();

    void Close()
    {
        docs.Dispose();
        tracks.Dispose();
        links.Dispose();
        directory.Dispose();
        counts.Dispose();
        terms.Dispose();
        archive.Dispose();
    }

    [ThreadStatic] static Dictionary<int, int>? hitsScratch;
    [ThreadStatic] static int[]? listScratch;
    [ThreadStatic] static uint[]? valuesScratch;

    /// <summary>
    /// Searches for a fingerprint (its raw values). <paramref name="duration"/> is the song's length in seconds: when
    /// it's given, only fingerprints of songs within 7 seconds of it count, as at AcoustID. Returns the best match for
    /// each AcoustID, best first, at most <paramref name="limit"/>.
    /// </summary>
    public List<FingerprintMatch> Search(ReadOnlySpan<uint> query, int? duration, int limit = 10)
    {
        var results = new List<FingerprintMatch>();
        Span<uint> queryTerms = stackalloc uint[Matching.QueryLength];
        int termCount = Matching.ExtractQuery(query, queryTerms);
        if (termCount == 0 || docs.Length == 0) return results;

        // Shared terms per doc.
        var hits = hitsScratch ??= new Dictionary<int, int>();
        hits.Clear();
        for (int i = 0; i < termCount; i++)
        {
            var list = Postings(queryTerms[i] >> (32 - IndexBuilder.TermBits));
            foreach (var doc in list) hits[doc] = hits.GetValueOrDefault(doc) + 1;
        }
        if (hits.Count == 0) return results;

        // The best candidates: at most 20, each with more than a tenth of the best one's count. Equal counts go in
        // AcoustID's fingerprint order.
        var candidates = hits.Select(pair => (Doc: pair.Key, Count: pair.Value)).ToList();
        candidates.Sort((a, b) => a.Count != b.Count ? b.Count.CompareTo(a.Count) : docs[a.Doc].FingerprintId.CompareTo(docs[b.Doc].FingerprintId));
        double floor = candidates[0].Count * Matching.MinCandidatePercent / 100.0;

        var scored = new List<(int Doc, float Score)>();
        var values = valuesScratch ??= new uint[4096];
        foreach (var (doc, count) in candidates.Take(Matching.MaxCandidates))
        {
            if (count <= floor) break;
            ref readonly var record = ref docs[doc];
            if (duration is int seconds && Math.Abs(record.Length - seconds) > Matching.MaxLengthDifference) continue;
            if (values.Length < record.Count) valuesScratch = values = new uint[record.Count];
            var stored = values.AsSpan(0, record.Count);
            archive.Read(record.Location, stored);
            float score = Matching.Compare(stored, query);
            if (score > Matching.MinScore) scored.Add((doc, score));
        }

        // Best first; the best fingerprint of each AcoustID answers for it.
        scored.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : docs[a.Doc].FingerprintId.CompareTo(docs[b.Doc].FingerprintId));
        var seen = new HashSet<int>();
        foreach (var (doc, score) in scored)
        {
            ref readonly var record = ref docs[doc];
            if (!seen.Add(record.Track)) continue;
            results.Add(new FingerprintMatch(score, tracks[record.Track].Gid.ToGuid(), record.FingerprintId, Recordings(record.Track)));
            if (results.Count == limit) break;
        }
        return results;
    }

    List<(Guid Mbid, int Submissions)> Recordings(int track)
    {
        ref readonly var t = ref tracks[track];
        var list = new List<(Guid, int)>(t.LinkCount);
        foreach (var link in links.Slice(t.FirstLink, t.LinkCount)) list.Add((link.Mbid.ToGuid(), link.SubmissionCount));
        list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        return list;
    }

    /// <summary>The docs that have a term (its top 28 bits).</summary>
    internal ReadOnlySpan<int> Postings(uint term)
    {
        int block = (int)(term >> IndexBuilder.BlockBits);
        long countsStart = directory[2 * block], countsEnd = directory[2 * block + 2];
        if (countsStart == countsEnd) return [];
        long bit = directory[2 * block + 1];
        long position = countsStart;
        int wanted = (int)(term & ((1 << IndexBuilder.BlockBits) - 1));
        int n = 0;
        for (int k = 0; k <= wanted; k++)
        {
            n = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = counts[position++];
                n |= (b & 0x7F) << shift;
                if (b < 0x80) break;
            }
            if (k < wanted) bit += EliasFano.Size(n, docs.Length);
        }
        if (n == 0) return [];
        var list = listScratch is { } scratch && scratch.Length >= n ? scratch : listScratch = new int[Math.Max(n, 1024)];
        fixed (byte* pointer = terms.Slice(0, 1))
            EliasFano.Read(pointer, bit, n, docs.Length, list);
        return list.AsSpan(0, n);
    }
}
