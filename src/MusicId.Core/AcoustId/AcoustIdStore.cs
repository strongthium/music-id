using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>A fingerprint match as an answer gives it: the score, the AcoustID, the fingerprint that matched, and the
/// recordings the AcoustID links to (most submitted first).</summary>
public sealed record AcoustIdMatch(float Score, Guid AcoustId, int FingerprintId, IReadOnlyList<(Guid Mbid, int Submissions)> Recordings)
{
    /// <summary>The tags most often sent with the AcoustID's fingerprints, when it has no recordings and some were
    /// sent: unchecked, as people's own files had them.</summary>
    public SubmittedTags? Submitted { get; init; }
}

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
    readonly (TermIndex Terms, int First)[] segments;
    readonly Patch? patch;
    readonly ArchiveReader archive;
    readonly MappedArray<TagRef>? tags;
    readonly TagArchiveReader tagArchive;
    /// <summary>A bit for each doc no longer searched, of the index's and the patch's; null when there are none.</summary>
    readonly ulong[]? dead;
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
        if (!AcoustIdManifest.Readable(manifest.Format) || manifest.Codec != codec.Id)
            throw new InvalidDataException("The AcoustID index was built by a different version of music-id.");
        if (patchManifest is not null
            && (!AcoustIdPatchManifest.Readable(patchManifest.Format) || patchManifest.Codec != codec.Id || patchManifest.BaseThrough != manifest.Through))
            throw new InvalidDataException("The AcoustID patch was made by a different version of music-id, or for another index.");

        var opened = new List<IDisposable>();
        try
        {
            docs = Open(new MappedArray<DocRecord>(Path.Combine(baseFolder, "docs.bin")));
            tracks = Open(new MappedArray<IndexTrack>(Path.Combine(baseFolder, "tracks.bin")));
            links = Open(new MappedArray<IndexLink>(Path.Combine(baseFolder, "links.bin")));
            if (docs.Length != manifest.AllDocs || tracks.Length != manifest.AllIndexTracks || links.Length != manifest.AllIndexLinks)
                throw new InvalidDataException("The AcoustID index's files don't match its manifest.");
            var list = new List<(TermIndex, int)>();
            long next = 0;
            foreach (var segment in manifest.SegmentsOf(Path.GetFileName(Path.TrimEndingDirectorySeparator(baseFolder))))
            {
                if (segment.First != next || segment.Docs < 0) throw new InvalidDataException("The AcoustID index's segments don't match its manifest.");
                list.Add((Open(new TermIndex(SegmentFolder(baseFolder, segment), segment.Docs)), (int)segment.First));
                next += segment.Docs;
            }
            if (next != docs.Length) throw new InvalidDataException("The AcoustID index's segments don't match its manifest.");
            segments = [.. list];
            if (patchManifest is not null) patch = Open(new Patch(index, patchManifest));
            archive = Open(new ArchiveReader(archiveFolder, codec));
            tagArchive = Open(new TagArchiveReader(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(archiveFolder)) ?? archiveFolder, "tags")));
            var tagsPath = Path.Combine(baseFolder, IndexTables.TagsFile);
            if (File.Exists(tagsPath) && new FileInfo(tagsPath).Length == tracks.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<TagRef>())
                tags = Open(new MappedArray<TagRef>(tagsPath));

            // Docs no longer searched: the index's own (rolled in before) and the patch's.
            int[] baseDead = manifest.DeadDocs > 0 ? IndexRoll.ReadInts(Path.Combine(baseFolder, "dead.bin")) : [];
            if (baseDead.Length != manifest.DeadDocs) throw new InvalidDataException("The AcoustID index's files don't match its manifest.");
            if (baseDead.Length > 0 || patch?.Dead.Length > 0)
            {
                long all = docs.Length + (patch?.Docs.Length ?? 0);
                dead = new ulong[(all + 63) / 64];
                foreach (var d in baseDead) MarkDead(d);
                if (patch is not null)
                    for (long i = 0; i < patch.Dead.Length; i++) MarkDead(patch.Dead[i]);
            }
        }
        catch
        {
            foreach (var resource in opened) resource.Dispose();
            throw;
        }
        BaseManifest = manifest;
        PatchManifest = patchManifest;
        Manifest = patchManifest is null ? manifest : patchManifest.Apply(manifest);

        T Open<T>(T resource) where T : IDisposable
        {
            opened.Add(resource);
            return resource;
        }
    }

    void MarkDead(int doc)
    {
        if (doc < 0 || doc >= (long)dead!.Length * 64) throw new InvalidDataException("The AcoustID index's dead docs don't match it.");
        dead[doc >> 6] |= 1UL << (doc & 63);
    }

    bool IsDead(int doc) => dead is not null && (dead[doc >> 6] & (1UL << (doc & 63))) != 0;

    /// <summary>The folder of a segment of term lists: below the folder of indexes, never outside it.</summary>
    internal static string SegmentFolder(string baseFolder, TermSegment segment)
    {
        var indexes = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseFolder)) ?? throw new InvalidDataException("The AcoustID index has no parent folder.");
        var parts = segment.Folder.Split('/');
        if (parts.Length == 0 || parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException($"The AcoustID index names a segment it can't have: {segment.Folder}.");
        return Path.Combine([indexes, .. parts]);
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

    /// <summary>How many segments of term lists a lookup reads, the patch's included.</summary>
    internal int SegmentCount => segments.Length + (patch is null ? 0 : 1);

    /// <summary>Bytes of the index's files, and the patch's, not counting the archive.</summary>
    public long Bytes => docs.Bytes + tracks.Bytes + links.Bytes + segments.Sum(s => s.Terms.Bytes) + (patch?.Bytes ?? 0);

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
        foreach (var (terms, _) in segments) terms.Dispose();
        patch?.Dispose();
        archive.Dispose();
        tags?.Dispose();
        tagArchive.Dispose();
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
        return matches.ConvertAll(match =>
        {
            var recordings = Recordings(match.Track);
            return new AcoustIdMatch(match.Score, AcoustIdOf(match.Track), match.FingerprintId, recordings)
            {
                Submitted = recordings.Count == 0 ? Submitted(match.Track) : null,
            };
        });
    }

    /// <summary>The tags most often sent with a track's fingerprints, or null when none were, or it's an index made
    /// before tags were kept.</summary>
    public SubmittedTags? Submitted(int track)
    {
        var tag = track < tracks.Length ? tags is null ? default : tags[track] : patch!.Tags is { } t ? t[track - tracks.Length] : default;
        return tag.Location == 0 ? null : tagArchive.Read(tag.Location) is { } found ? found with { Submissions = tag.Count } : null;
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
        foreach (var value in query)
        {
            uint term = TermIndex.Term(value);
            foreach (var (terms, first) in segments) Count(terms.Postings(term), first, hits);
            if (patch is not null) Count(patch.Terms.Postings(term), (int)docs.Length, hits);
        }
    }

    void Count(ReadOnlySpan<int> postings, int first, Dictionary<int, int> hits)
    {
        if (dead is null)
            foreach (var p in postings)
            {
                int doc = first + p;
                hits[doc] = hits.GetValueOrDefault(doc) + 1;
            }
        else
            foreach (var p in postings)
            {
                int doc = first + p;
                if (!IsDead(doc)) hits[doc] = hits.GetValueOrDefault(doc) + 1;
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

    /// <summary>Whether a doc is searched: every doc but those a patch replaced.</summary>
    internal bool IsLive(int doc) => !IsDead(doc);

    sealed class Patch : IDisposable
    {
        public readonly MappedArray<DocRecord> Docs;
        public readonly MappedArray<IndexTrack> Tracks;
        public readonly MappedArray<IndexLink> Links;
        public readonly MappedArray<int> Dead;
        public readonly MappedArray<KeyValue> Moved;
        public readonly MappedArray<KeyValue> Remap;
        public readonly MappedArray<TagRef>? Tags;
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
            var tagsPath = Path.Combine(folder, IndexTables.TagsFile);
            if (File.Exists(tagsPath) && new FileInfo(tagsPath).Length == Tracks.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<TagRef>())
                Tags = new MappedArray<TagRef>(tagsPath);
            if (Docs.Length != manifest.NewDocs || Dead.Length != manifest.DeadDocs || Moved.Length != manifest.MovedDocs
                || Remap.Length != manifest.RemappedTracks || Tracks.Length != manifest.PatchTracks || Links.Length != manifest.PatchLinks)
                throw new InvalidDataException("The AcoustID patch's files don't match its manifest.");
        }

        public long Bytes => Docs.Bytes + Tracks.Bytes + Links.Bytes + Dead.Bytes + Moved.Bytes + Remap.Bytes + Terms.Bytes;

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
            Tags?.Dispose();
            Terms.Dispose();
        }
    }
}
