using System.Runtime.InteropServices;
using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>A fingerprint match as an answer gives it: the score, the AcoustID, the fingerprint that matched, and the
/// recordings the AcoustID links to (most submitted first).</summary>
public sealed record AcoustIdMatch(float Score, Guid AcoustId, int FingerprintId, IReadOnlyList<(Guid Mbid, int Submissions)> Recordings);

/// <summary>
/// The AcoustID index, memory-mapped: the docs (the fingerprints of AcoustIDs with a link), their tracks and links,
/// and the term lists. As an <see cref="IFingerprintIndex"/> it counts shared terms and reads fingerprints from the
/// archive; the search itself is <see cref="FingerprintMatcher"/>.
/// </summary>
public sealed unsafe class AcoustIdStore : IFingerprintIndex, IDisposable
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

    [ThreadStatic] static int[]? listScratch;

    /// <summary>
    /// Searches for a fingerprint (its raw values) through <see cref="FingerprintMatcher"/>. <paramref name="duration"/>
    /// is the song's length in seconds, or null when it isn't known. Returns the best match for each AcoustID, best
    /// first, at most <paramref name="limit"/>.
    /// </summary>
    public List<AcoustIdMatch> Search(ReadOnlySpan<uint> query, int? duration, int limit = FingerprintMatcher.MaxResults,
        int lengthDifference = FingerprintMatcher.LengthDifference)
    {
        var matches = FingerprintMatcher.Match(this, query, duration, limit, lengthDifference);
        return matches.ConvertAll(match => new AcoustIdMatch(match.Score, AcoustIdOf(match.Track), match.FingerprintId, Recordings(match.Track)));
    }

    /// <summary>The AcoustID (its gid) of a track in the index.</summary>
    public Guid AcoustIdOf(int track) => tracks[track].Gid.ToGuid();

    /// <summary>The recordings a track in the index links to, the most submitted first.</summary>
    public List<(Guid Mbid, int Submissions)> Recordings(int track)
    {
        ref readonly var t = ref tracks[track];
        var list = new List<(Guid, int)>(t.LinkCount);
        foreach (var link in links.Slice(t.FirstLink, t.LinkCount)) list.Add((link.Mbid.ToGuid(), link.SubmissionCount));
        list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        return list;
    }

    public void CountHits(ReadOnlySpan<uint> terms, Dictionary<int, int> hits)
    {
        foreach (var term in terms)
            foreach (var doc in Postings(term >> (32 - IndexBuilder.TermBits)))
                hits[doc] = hits.GetValueOrDefault(doc) + 1;
    }

    public int FingerprintId(int doc) => docs[doc].FingerprintId;

    public int Length(int doc) => docs[doc].Length;

    public int Track(int doc) => docs[doc].Track;

    public int Count(int doc) => docs[doc].Count;

    public void Read(int doc, Span<uint> values) => archive.Read(docs[doc].Location, values);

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
