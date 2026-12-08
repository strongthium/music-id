using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>A fingerprint match as an answer gives it: the score, the AcoustID, the fingerprint that matched, and the
/// recordings the AcoustID links to (most submitted first).</summary>
public sealed record AcoustIdMatch(float Score, Guid AcoustId, int FingerprintId, IReadOnlyList<(Guid Mbid, int Submissions)> Recordings);

/// <summary>
/// The AcoustID index, memory-mapped: the docs (every fingerprint), their tracks and links, and the term lists, with
/// the patch of the days since it was built (<see cref="IndexPatch"/>) when there is one. Docs and tracks of the patch
/// are numbered after the index's. As an <see cref="IFingerprintIndex"/> it counts shared terms and reads fingerprints
/// from the archive; the search itself is <see cref="FingerprintMatcher"/>.
/// </summary>
public sealed class AcoustIdStore : IFingerprintIndex, IDisposable
{
    readonly MappedArray<DocRecord> docs;
    readonly MappedArray<IndexTrack> tracks;
    readonly MappedArray<IndexLink> links;
    readonly TermIndex terms;
    readonly Patch? patch;
    readonly ArchiveReader archive;
    int users = 1;

    /// <summary>Opens an index, or a patch (a folder with <c>patch.json</c>) with the index it belongs to.</summary>
    public AcoustIdStore(string index, string archiveFolder)
    {
        Folder = index;
        string baseFolder = index;
        AcoustIdPatchManifest? patchManifest = null;
        var patchFile = Path.Combine(index, AcoustIdPatchManifest.FileName);
        if (File.Exists(patchFile))
        {
            patchManifest = JsonSerializer.Deserialize<AcoustIdPatchManifest>(File.ReadAllText(patchFile), AcoustIdReplay.Json.Options)
                ?? throw new InvalidDataException("The AcoustID patch has no manifest.");
            baseFolder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(index))
                ?? throw new InvalidDataException("The AcoustID patch isn't beside an index.");
        }
        BaseFolder = baseFolder;
        var manifest = JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(Path.Combine(baseFolder, AcoustIdManifest.FileName)), AcoustIdReplay.Json.Options)
            ?? throw new InvalidDataException("The AcoustID index has no manifest.");
        var codec = FingerprintCodec.Default;
        if (manifest.Format != AcoustIdManifest.CurrentFormat || manifest.Codec != codec.Id)
            throw new InvalidDataException("The AcoustID index was built by a different version of music-id.");
        if (patchManifest is not null
            && (patchManifest.Format != AcoustIdPatchManifest.CurrentFormat || patchManifest.Codec != codec.Id || patchManifest.BaseThrough != manifest.Through))
            throw new InvalidDataException("The AcoustID patch was made by a different version of music-id, or for another index.");

        docs = new MappedArray<DocRecord>(Path.Combine(baseFolder, "docs.bin"));
        tracks = new MappedArray<IndexTrack>(Path.Combine(baseFolder, "tracks.bin"));
        links = new MappedArray<IndexLink>(Path.Combine(baseFolder, "links.bin"));
        terms = new TermIndex(baseFolder, docs.Length);
        if (docs.Length != manifest.Docs || tracks.Length != manifest.Tracks || links.Length != manifest.Links)
            throw new InvalidDataException("The AcoustID index's files don't match its manifest.");
        if (patchManifest is not null) patch = new Patch(index, patchManifest);
        archive = new ArchiveReader(archiveFolder, codec);
        BaseManifest = manifest;
        PatchManifest = patchManifest;
        Manifest = patchManifest is null ? manifest : patchManifest.Apply(manifest);
    }

    /// <summary>The folder opened: the patch's, when there is one, or the index's.</summary>
    public string Folder { get; }

    /// <summary>The index's folder.</summary>
    public string BaseFolder { get; }

    /// <summary>The index and its patch together.</summary>
    public AcoustIdManifest Manifest { get; }

    public AcoustIdManifest BaseManifest { get; }

    public AcoustIdPatchManifest? PatchManifest { get; }

    /// <summary>How many docs there are, those of the patch and those no longer searched included: docs are numbered
    /// below this.</summary>
    public long Docs => docs.Length + (patch?.Docs.Length ?? 0);

    internal long BaseDocs => docs.Length;

    internal TermIndex BaseTerms => terms;

    internal TermIndex? PatchTerms => patch?.Terms;

    /// <summary>Bytes of the index's files, and the patch's, not counting the archive.</summary>
    public long Bytes => docs.Bytes + tracks.Bytes + links.Bytes + terms.Bytes + (patch?.Bytes ?? 0);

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
        terms.Dispose();
        patch?.Dispose();
        archive.Dispose();
    }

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

    ref readonly IndexTrack TrackRecord(int track) =>
        ref (track < tracks.Length ? ref tracks[track] : ref patch!.Tracks[track - tracks.Length]);

    /// <summary>The AcoustID (its gid) of a track.</summary>
    public Guid AcoustIdOf(int track) => TrackRecord(track).Gid.ToGuid();

    /// <summary>AcoustID's own id of a track.</summary>
    internal int TrackId(int track) => TrackRecord(track).Id;

    /// <summary>The recordings a track links to, the most submitted first.</summary>
    public List<(Guid Mbid, int Submissions)> Recordings(int track)
    {
        ref readonly var t = ref TrackRecord(track);
        var from = track < tracks.Length ? links : patch!.Links;
        var list = new List<(Guid, int)>(t.LinkCount);
        foreach (var link in from.Slice(t.FirstLink, t.LinkCount)) list.Add((link.Mbid.ToGuid(), link.SubmissionCount));
        list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        return list;
    }

    public void CountHits(ReadOnlySpan<uint> query, Dictionary<int, int> hits)
    {
        if (patch is null)
        {
            foreach (var term in query)
                foreach (var doc in terms.Postings(TermIndex.Term(term)))
                    hits[doc] = hits.GetValueOrDefault(doc) + 1;
            return;
        }
        int first = (int)docs.Length;
        foreach (var term in query)
        {
            foreach (var doc in terms.Postings(TermIndex.Term(term)))
                if (!patch.IsDead(doc)) hits[doc] = hits.GetValueOrDefault(doc) + 1;
            foreach (var doc in patch.Terms.Postings(TermIndex.Term(term)))
                hits[first + doc] = hits.GetValueOrDefault(first + doc) + 1;
        }
    }

    ref readonly DocRecord Doc(int doc) => ref (doc < docs.Length ? ref docs[doc] : ref patch!.Docs[doc - docs.Length]);

    public int FingerprintId(int doc) => Doc(doc).FingerprintId;

    public int Length(int doc) => Doc(doc).Length;

    public int Track(int doc)
    {
        if (patch is null) return docs[doc].Track;
        if (doc >= docs.Length) return patch.Docs[doc - docs.Length].Track;
        if (Patch.Find(patch.Moved, doc) is int moved) return moved;
        int track = docs[doc].Track;
        return Patch.Find(patch.Remap, track) ?? track;
    }

    public int Count(int doc) => Doc(doc).Count;

    public void Read(int doc, Span<uint> values) => archive.Read(Doc(doc).Location, values);

    internal ulong Location(int doc) => Doc(doc).Location;

    /// <summary>Whether a doc is searched: every doc but those of the index the patch replaced.</summary>
    internal bool IsLive(int doc) => patch is null || doc >= docs.Length || !patch.IsDead(doc);

    sealed class Patch : IDisposable
    {
        public readonly MappedArray<DocRecord> Docs;
        public readonly MappedArray<IndexTrack> Tracks;
        public readonly MappedArray<IndexLink> Links;
        public readonly MappedArray<int> Dead;
        public readonly MappedArray<KeyValue> Moved;
        public readonly MappedArray<KeyValue> Remap;
        public readonly TermIndex Terms;

        public Patch(string folder, AcoustIdPatchManifest manifest)
        {
            Docs = new MappedArray<DocRecord>(Path.Combine(folder, "docs.bin"));
            Tracks = new MappedArray<IndexTrack>(Path.Combine(folder, "tracks.bin"));
            Links = new MappedArray<IndexLink>(Path.Combine(folder, "links.bin"));
            Dead = new MappedArray<int>(Path.Combine(folder, "dead.bin"));
            Moved = new MappedArray<KeyValue>(Path.Combine(folder, "moved.bin"));
            Remap = new MappedArray<KeyValue>(Path.Combine(folder, "remap.bin"));
            Terms = new TermIndex(folder, Docs.Length);
            if (Docs.Length != manifest.NewDocs || Dead.Length != manifest.DeadDocs || Moved.Length != manifest.MovedDocs
                || Remap.Length != manifest.RemappedTracks || Tracks.Length != manifest.PatchTracks || Links.Length != manifest.PatchLinks)
                throw new InvalidDataException("The AcoustID patch's files don't match its manifest.");
        }

        public long Bytes => Docs.Bytes + Tracks.Bytes + Links.Bytes + Dead.Bytes + Moved.Bytes + Remap.Bytes + Terms.Bytes;

        public bool IsDead(int doc)
        {
            long low = 0, high = Dead.Length;
            while (low < high)
            {
                long mid = (low + high) >>> 1;
                int value = Dead[mid];
                if (value == doc) return true;
                if (value < doc) low = mid + 1; else high = mid;
            }
            return false;
        }

        public static int? Find(MappedArray<KeyValue> pairs, int key)
        {
            long low = 0, high = pairs.Length;
            while (low < high)
            {
                long mid = (low + high) >>> 1;
                ref readonly var pair = ref pairs[mid];
                if (pair.Key == key) return pair.Value;
                if (pair.Key < key) low = mid + 1; else high = mid;
            }
            return null;
        }

        public void Dispose()
        {
            Docs.Dispose();
            Tracks.Dispose();
            Links.Dispose();
            Dead.Dispose();
            Moved.Dispose();
            Remap.Dispose();
            Terms.Dispose();
        }
    }
}
