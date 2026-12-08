using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>What a patch holds, in its <c>patch.json</c>. <see cref="Docs"/>, <see cref="Tracks"/>, <see cref="Links"/>
/// and <see cref="Fingerprints"/> are for the index and its patch together.</summary>
public sealed record AcoustIdPatchManifest(
    int Format,
    string Codec,
    string Base,
    DateOnly BaseThrough,
    DateOnly Through,
    DateTime Built,
    long NewDocs,
    long DeadDocs,
    long MovedDocs,
    long RemappedTracks,
    long PatchTracks,
    long PatchLinks,
    long Postings,
    long Docs,
    long Tracks,
    long Links,
    long Fingerprints)
{
    /// <summary>2 adds what a roll-in needs (<c>sources.bin</c>, <c>replaced.bin</c>, <c>loose.bin</c>). A patch of
    /// format 1 is still searched, but is made again before it's rolled in.</summary>
    public const int CurrentFormat = 2;
    public const string FileName = "patch.json";

    public static bool Readable(int format) => format is 1 or CurrentFormat;

    /// <summary>How many of the index's docs the patch adds, drops or moves.</summary>
    public long Changes => NewDocs + DeadDocs + MovedDocs;

    /// <summary>The index's manifest with the patch's day and counts.</summary>
    public AcoustIdManifest Apply(AcoustIdManifest index) => index with
    {
        Through = Through, Built = Built, Docs = Docs, Tracks = Tracks, Links = Links,
        Postings = index.Postings + Postings, Fingerprints = Fingerprints,
    };
}

/// <summary>
/// Brings an index up to date with the days replayed since it was built, without building it again: only the
/// fingerprints, tracks and links those days touched (<see cref="AcoustIdChanges"/>) are looked at, and only new
/// fingerprints are read from the archive. The server searches the index and the patch together, and answers as an
/// index built in full would. Files, in a folder beside the index's:
/// <list type="bullet">
/// <item><c>docs.bin</c>: the new docs, numbered after the index's;</item>
/// <item><c>tracks.bin</c>, <c>links.bin</c>: the AcoustIDs that are new or answer differently now (a merge, a link
/// added, changed or disabled), numbered after the index's tracks, with their links;</item>
/// <item><c>dead.bin</c>: the index's docs no longer searched, because their fingerprint was replaced;</item>
/// <item><c>moved.bin</c>: the index's docs whose fingerprint is under another AcoustID now, and that one's track;</item>
/// <item><c>remap.bin</c>: the index's tracks that the patch answers for now, and the patch's track that does;</item>
/// <item><c>terms.bin</c>, <c>counts.bin</c>, <c>directory.bin</c>: the new docs' terms (<see cref="TermIndex"/>);</item>
/// <item><c>sources.bin</c>, <c>replaced.bin</c>, <c>loose.bin</c>: for a roll-in, the links before combining of each
/// track answered again, the index's tracks whose links those replace, and what's kept but not indexed;</item>
/// <item><c>patch.json</c>: written last (<see cref="AcoustIdPatchManifest"/>).</item>
/// </list>
/// A patch always holds everything since its index was built, so each one replaces the last, and is rolled into a new
/// index from time to time (<see cref="IndexRoll"/>), its term lists kept as they are.
/// </summary>
internal static class IndexPatch
{
    const int ChunkDocs = 1 << 12;

    /// <summary>
    /// Builds the patch of <paramref name="index"/> for everything replayed since it was built, into
    /// <paramref name="output"/>. Returns null when the changes can't be patched: an AcoustID merge undone or moved
    /// elsewhere, or more new fingerprints than a patch is meant for. Then the index has to be built in full.
    /// </summary>
    public static AcoustIdPatchManifest? Build(string index, AcoustIdReplay replay, AcoustIdChanges changes, string output,
        Action<double, string>? progress, CancellationToken cancel)
    {
        var through = replay.Through ?? throw new InvalidOperationException("Nothing has been replayed yet.");
        var manifest = JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(Path.Combine(index, AcoustIdManifest.FileName)), AcoustIdReplay.Json.Options)
            ?? throw new InvalidDataException("The AcoustID index has no manifest.");
        if (!IndexTables.Has(index)) return null;

        progress?.Invoke(0, "Looking at what changed…");
        using var baseTracks = new MappedArray<IndexTrack>(Path.Combine(index, "tracks.bin"));
        using var baseLinks = new MappedArray<IndexLink>(Path.Combine(index, "links.bin"));
        using var baseDocs = new MappedArray<DocRecord>(Path.Combine(index, "docs.bin"));
        // Read whole, in one pass: on a hard disk, looking up thousands of ids in them one by one would cost a seek each.
        var trackOf = ReadAll(Path.Combine(index, "update-tracks.bin"));
        var docOf = ReadAll(Path.Combine(index, "update-docs.bin"));
        using var sources = new MappedArray<SourceLink>(Path.Combine(index, "update-links.bin"));
        using var loose = new MappedArray<int>(Path.Combine(index, "update-loose.bin"));
        if (baseTracks.Length != manifest.AllIndexTracks || baseDocs.Length != manifest.AllDocs || loose.Length < 2 || loose.Length != 2 + loose[0] + loose[1])
            throw new InvalidDataException("The AcoustID index's update tables don't match it.");

        var tracks = replay.Tracks;
        var fingerprints = replay.Fingerprints;
        var links = replay.Links;
        long trackCount = tracks.Capacity, linkCount = replay.LinkCount;
        int Resolve(int t) => IndexTables.Resolve(tracks, trackCount, t);
        int BaseTrackOf(int t) => t >= 0 && t < trackOf.Length ? trackOf[t] : -1;

        var looseFingerprints = new HashSet<int>();
        for (int i = 0; i < loose[0]; i++) looseFingerprints.Add(loose[2 + i]);
        var fingerprintIds = new SortedSet<int>(changes.Fingerprints);
        fingerprintIds.UnionWith(looseFingerprints);
        var linkIds = new SortedSet<int>(changes.Links.Where(l => l >= 0 && l < linkCount));
        for (int i = 0; i < loose[1]; i++) linkIds.Add(loose[2 + loose[0] + i]);
        if (fingerprintIds.Count > Math.Max(manifest.Docs / 20, 100_000)) return null;

        // The index's tracks whose root changed: a track that was a root merged into another. A track merged into a root
        // before has to stay with it; one that leaves it (a merge undone or moved) can't be patched.
        var remapRoot = new Dictionary<int, int>();
        foreach (var t in changes.Tracks)
        {
            int now = Resolve(t), b = BaseTrackOf(t);
            if (b < 0) continue;
            int then = baseTracks[b].Id;
            if (then == t)
            {
                if (now < 0) return null;
                remapRoot[b] = now;
            }
            else if (Resolve(then) != now) return null;
        }
        int Effective(int b) => remapRoot.TryGetValue(b, out var r) ? r : baseTracks[b].Id;

        // The roots to answer again: those of changed tracks and links.
        var roots = new HashSet<int>();
        foreach (var t in changes.Tracks)
            if (Resolve(t) is var r and >= 0) roots.Add(r);
        var linkRoot = new Dictionary<int, int>(linkIds.Count);
        foreach (var l in linkIds)
        {
            int track = links[l].Track, now = Resolve(track), b = BaseTrackOf(track);
            if (b >= 0 && Effective(b) != now) return null;
            linkRoot[l] = now;
            if (now >= 0) roots.Add(now);
        }

        // The fingerprints: new, replaced, or under another AcoustID now.
        progress?.Invoke(0.1, "Finding the new fingerprints…");
        var added = new List<(int Id, int Root)>();
        var dead = new List<int>();
        var moved = new List<(int Doc, int Root)>();
        long newFingerprints = 0;
        // Kept but not indexed now, as an index built in full would leave them (IndexTables.Compute): those looked at
        // here are all there can be, since a fingerprint or link not touched keeps the track it had.
        var stillLoose = new List<int>();
        foreach (var id in fingerprintIds)
        {
            if (id <= 0 || id >= fingerprints.Capacity) continue;
            ref var state = ref fingerprints[id];
            int now = state.Location != 0 ? Resolve(state.Track) : -1;
            if (state.Location != 0 && now < 0) stillLoose.Add(id);
            int d = id < docOf.Length ? docOf[id] : -1;
            if (d >= 0)
            {
                ref readonly var doc = ref baseDocs[d];
                if (state.Location != doc.Location)
                {
                    dead.Add(d);
                    if (now >= 0) added.Add((id, now));
                }
                else if (now < 0) dead.Add(d);
                else if (now != Effective(doc.Track)) moved.Add((d, now));
            }
            else
            {
                if (state.Location != 0 && !looseFingerprints.Contains(id)) newFingerprints++;
                if (now >= 0) added.Add((id, now));
            }
            if (now >= 0 && !roots.Contains(now) && (BaseTrackOf(now) is var b && (b < 0 || Effective(b) != now))) roots.Add(now);
        }
        var targeted = new HashSet<int>(added.Select(a => a.Root).Concat(moved.Select(m => m.Root)));

        // Each root's index tracks: those that resolve to it now.
        var groups = new Dictionary<int, List<int>>();
        void Join(int r, int b)
        {
            if (!groups.TryGetValue(r, out var list)) groups[r] = list = [];
            if (!list.Contains(b)) list.Add(b);
        }
        foreach (var (b, r) in remapRoot) Join(r, b);
        foreach (var r in roots)
            if (BaseTrackOf(r) is var b and >= 0 && !remapRoot.ContainsKey(b) && baseTracks[b].Id == r) Join(r, b);

        // Each root's tags: the best of the AcoustID tracks that resolve to it. Those not touched since the index resolve
        // to it through its index tracks; those touched are followed again.
        var tagTable = replay.TrackTagTable;
        var bestTags = new Dictionary<int, TrackTags>();
        void Consider(int r, int t)
        {
            if (t <= 0 || t >= tagTable.Capacity) return;
            var tags = tagTable[t];
            if (tags.Meta > 0 && (!bestTags.TryGetValue(r, out var now) || now.BeatenBy(tags.Meta, tags.Count))) bestTags[r] = tags;
        }
        var touchedTracks = new HashSet<int>(changes.Tracks);
        var rootOfBase = new Dictionary<int, int>();
        foreach (var r in roots)
            if (groups.TryGetValue(r, out var bs)) foreach (var b in bs) rootOfBase[b] = r;
        if (rootOfBase.Count > 0)
        {
            var grouped = new bool[baseTracks.Length];
            foreach (var b in rootOfBase.Keys) grouped[b] = true;
            for (int t = 1; t < trackOf.Length; t++)
                if (trackOf[t] is var b and >= 0 && grouped[b] && !touchedTracks.Contains(t)) Consider(rootOfBase[b], t);
        }
        foreach (var t in touchedTracks)
            if (Resolve(t) is var r and >= 0 && roots.Contains(r)) Consider(r, t);
        using var baseTags = File.Exists(Path.Combine(index, IndexTables.TagsFile))
            && new FileInfo(Path.Combine(index, IndexTables.TagsFile)).Length == baseTracks.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<TagRef>()
            ? new MappedArray<TagRef>(Path.Combine(index, IndexTables.TagsFile)) : null;
        var patchTags = new List<TagRef>();
        TagRef TagsOfRoot(int r)
        {
            if (!bestTags.TryGetValue(r, out var best)) return default;
            return IndexTables.Resolve(replay, [best])[0];
        }

        // Each root's links, combined again: its index tracks' links as they were, except those changed since, and the
        // changed ones as they are now.
        progress?.Invoke(0.2, "Combining the links…");
        var touchedKeys = new HashSet<(int Track, ulong Hi, ulong Lo)>();
        var linksByRoot = new Dictionary<int, List<int>>();
        foreach (var l in linkIds)
        {
            ref var link = ref links[l];
            touchedKeys.Add((link.Track, link.Mbid.Hi, link.Mbid.Lo));
            if (link.Disabled != 0 || linkRoot[l] < 0) continue;
            if (!linksByRoot.TryGetValue(linkRoot[l], out var list)) linksByRoot[linkRoot[l]] = list = [];
            list.Add(l);
        }

        long baseTrackCount = baseTracks.Length;
        var patchTracks = new List<IndexTrack>();
        var patchLinks = new List<IndexLink>();
        var patchIndex = new Dictionary<int, int>();
        var remap = new List<KeyValue>();
        long replacedLinks = 0;
        var entries = new List<(ulong Hi, ulong Lo, int Track, int Count)>();
        var combined = new List<IndexLink>();
        // For a roll-in: the links of each track answered again, before combining, and the index's tracks whose links
        // those replace.
        var newSources = new List<SourceLink>();
        var replaced = new List<int>();
        foreach (var r in roots.Order())
        {
            var bases = groups.GetValueOrDefault(r) ?? [];
            entries.Clear();
            foreach (var b in bases)
                foreach (var source in SourcesOf(sources, b))
                    if (!touchedKeys.Contains((source.Track, source.Mbid.Hi, source.Mbid.Lo)))
                        entries.Add((source.Mbid.Hi, source.Mbid.Lo, source.Track, source.SubmissionCount));
            if (linksByRoot.TryGetValue(r, out var changed))
                foreach (var l in changed)
                {
                    ref var link = ref links[l];
                    entries.Add((link.Mbid.Hi, link.Mbid.Lo, link.Track, link.SubmissionCount));
                }
            entries.Sort((a, b) => a.Hi != b.Hi ? a.Hi.CompareTo(b.Hi) : a.Lo != b.Lo ? a.Lo.CompareTo(b.Lo) : a.Track.CompareTo(b.Track));
            combined.Clear();
            for (int i = 0; i < entries.Count;)
            {
                var (hi, lo, _, _) = entries[i];
                long sum = 0;
                for (; i < entries.Count && entries[i].Hi == hi && entries[i].Lo == lo; i++) sum += entries[i].Count;
                combined.Add(new IndexLink { Mbid = new(hi, lo), SubmissionCount = (int)Math.Min(sum, int.MaxValue) });
            }

            var gid = tracks[r].Gid;
            var tag = TagsOfRoot(r);
            int answering;
            if (bases.Count == 1 && baseTracks[bases[0]].Id == r && Same(baseTracks[bases[0]], gid, baseLinks, combined)
                && (baseTags is null ? default : baseTags[bases[0]]) is var was && was.Location == tag.Location && was.Count == tag.Count)
                answering = bases[0];
            else if (bases.Count == 0 && combined.Count == 0 && !targeted.Contains(r))
                continue;
            else
            {
                answering = (int)(baseTrackCount + patchTracks.Count);
                patchIndex[r] = answering;
                patchTracks.Add(new IndexTrack { Gid = gid, Id = r, FirstLink = (uint)patchLinks.Count, LinkCount = combined.Count });
                patchLinks.AddRange(combined);
                patchTags.Add(tag);
                foreach (var b in bases)
                {
                    remap.Add(new KeyValue { Key = b, Value = answering });
                    replacedLinks += baseTracks[b].LinkCount;
                }
            }
            replaced.AddRange(bases);
            foreach (var (hi, lo, track, count) in entries)
                newSources.Add(new SourceLink { IndexTrack = answering, Track = track, Mbid = new(hi, lo), SubmissionCount = count });
        }

        // A root without a track of the patch's is answered by its own index track.
        int Unified(int r)
        {
            if (patchIndex.TryGetValue(r, out var u)) return u;
            int b = BaseTrackOf(r);
            return b >= 0 && Effective(b) == r ? b : -1;
        }
        var newDocs = new DocRecord[added.Count];
        for (int i = 0; i < added.Count; i++)
        {
            var (id, r) = added[i];
            ref var state = ref fingerprints[id];
            int track = Unified(r);
            if (track < 0) return null;
            newDocs[i] = new DocRecord { Location = state.Location, FingerprintId = id, Track = track, Length = state.Length, Count = state.Count };
        }
        var movedDocs = new List<KeyValue>(moved.Count);
        foreach (var (d, r) in moved)
        {
            int track = Unified(r);
            if (track < 0) return null;
            movedDocs.Add(new KeyValue { Key = d, Value = track });
        }

        cancel.ThrowIfCancellationRequested();
        Directory.CreateDirectory(output);
        long postings = WriteTerms(newDocs, replay, output, progress, cancel);
        dead.Sort();
        movedDocs.Sort((a, b) => a.Key.CompareTo(b.Key));
        remap.Sort((a, b) => a.Key.CompareTo(b.Key));
        TermIndex.Save(Path.Combine(output, "docs.bin"), newDocs.AsSpan());
        TermIndex.Save(Path.Combine(output, "tracks.bin"), patchTracks.ToArray().AsSpan());
        TermIndex.Save(Path.Combine(output, "links.bin"), patchLinks.ToArray().AsSpan());
        TermIndex.Save(Path.Combine(output, "dead.bin"), dead.Distinct().ToArray().AsSpan());
        TermIndex.Save(Path.Combine(output, "moved.bin"), movedDocs.ToArray().AsSpan());
        TermIndex.Save(Path.Combine(output, "remap.bin"), remap.ToArray().AsSpan());

        newSources.Sort((a, b) => a.IndexTrack != b.IndexTrack ? a.IndexTrack.CompareTo(b.IndexTrack)
            : a.Mbid.Hi != b.Mbid.Hi ? a.Mbid.Hi.CompareTo(b.Mbid.Hi) : a.Mbid.Lo != b.Mbid.Lo ? a.Mbid.Lo.CompareTo(b.Mbid.Lo) : a.Track.CompareTo(b.Track));
        replaced.Sort();
        var looseLinks = linkIds.Where(l => links[l].Disabled == 0 && linkRoot[l] < 0).ToList();
        var looseFile = new int[2 + stillLoose.Count + looseLinks.Count];
        looseFile[0] = stillLoose.Count;
        looseFile[1] = looseLinks.Count;
        stillLoose.CopyTo(looseFile, 2);
        looseLinks.CopyTo(looseFile, 2 + stillLoose.Count);
        TermIndex.Save(Path.Combine(output, "sources.bin"), newSources.ToArray().AsSpan());
        TermIndex.Save(Path.Combine(output, "replaced.bin"), replaced.Distinct().ToArray().AsSpan());
        TermIndex.Save(Path.Combine(output, "loose.bin"), looseFile.AsSpan());
        TermIndex.Save(Path.Combine(output, IndexTables.TagsFile), patchTags.ToArray().AsSpan());

        var patch = new AcoustIdPatchManifest(AcoustIdPatchManifest.CurrentFormat, manifest.Codec, Path.GetFileName(Path.TrimEndingDirectorySeparator(index)),
            manifest.Through, through, DateTime.UtcNow,
            newDocs.Length, dead.Count, movedDocs.Count, remap.Count, patchTracks.Count, patchLinks.Count, postings,
            manifest.Docs - dead.Count + newDocs.Length, manifest.Tracks - remap.Count + patchTracks.Count,
            manifest.Links - replacedLinks + patchLinks.Count, manifest.Fingerprints + newFingerprints);
        File.WriteAllText(Path.Combine(output, AcoustIdPatchManifest.FileName), JsonSerializer.Serialize(patch, AcoustIdReplay.Json.Options));
        return patch;
    }

    static int[] ReadAll(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        if (file.Length % 4 != 0) throw new InvalidDataException($"{Path.GetFileName(path)} isn't a whole number of records.");
        var values = new int[file.Length / 4];
        file.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    /// <summary>An index track's links as they were, from <c>update-links.bin</c> (sorted by index track).</summary>
    static ReadOnlySpan<SourceLink> SourcesOf(MappedArray<SourceLink> sources, int track)
    {
        long low = 0, high = sources.Length;
        while (low < high)
        {
            long mid = (low + high) >>> 1;
            if (sources[mid].IndexTrack < track) low = mid + 1; else high = mid;
        }
        long end = low;
        while (end < sources.Length && sources[end].IndexTrack == track) end++;
        return end == low ? [] : sources.Slice(low, (int)(end - low));
    }

    static bool Same(in IndexTrack track, Gid gid, MappedArray<IndexLink> links, List<IndexLink> combined)
    {
        if (track.Gid.Hi != gid.Hi || track.Gid.Lo != gid.Lo || track.LinkCount != combined.Count) return false;
        for (int i = 0; i < combined.Count; i++)
        {
            ref readonly var link = ref links[track.FirstLink + i];
            if (link.Mbid.Hi != combined[i].Mbid.Hi || link.Mbid.Lo != combined[i].Mbid.Lo || link.SubmissionCount != combined[i].SubmissionCount) return false;
        }
        return true;
    }

    /// <summary>The new docs' terms, read from the archive in the order it keeps them.</summary>
    static long WriteTerms(DocRecord[] docs, AcoustIdReplay replay, string output, Action<double, string>? progress, CancellationToken cancel)
    {
        var order = new int[docs.Length];
        {
            var locations = new ulong[docs.Length];
            for (int d = 0; d < docs.Length; d++) (order[d], locations[d]) = (d, docs[d].Location);
            Array.Sort(locations, order);
        }
        var buckets = new List<ulong>[TermIndex.Buckets];
        for (int b = 0; b < buckets.Length; b++) buckets[b] = [];
        if (docs.Length > 0)
        {
            using var archive = new ArchiveFiles(replay.ArchiveFolder, replay.Codec);
            int chunks = (docs.Length + ChunkDocs - 1) / ChunkDocs, done = 0;
            var results = new List<ulong>[chunks][];
            Parallel.For(0, chunks, new ParallelOptions { CancellationToken = cancel }, c =>
            {
                results[c] = IndexBuilder.TermsOf(archive, docs, order, c * ChunkDocs, Math.Min(docs.Length, (c + 1) * ChunkDocs), 0);
                int n = Interlocked.Increment(ref done);
                progress?.Invoke(0.3 + 0.5 * n / chunks, $"Indexing the new fingerprints: {Math.Min(docs.Length, (long)n * ChunkDocs):N0} of {docs.Length:N0}…");
            });
            foreach (var perBucket in results)
                for (int b = 0; b < buckets.Length; b++) buckets[b].AddRange(perBucket[b]);
        }
        return TermIndex.Write(output, docs.Length, b =>
        {
            var list = buckets[b];
            var raw = new byte[list.Count * 6];
            for (int i = 0; i < list.Count; i++)
            {
                ulong value = list[i];
                for (int k = 0; k < 6; k++) raw[6 * i + k] = (byte)(value >> (8 * k));
            }
            buckets[b] = null!;
            return (raw, list.Count);
        }, fraction => progress?.Invoke(0.8 + 0.2 * fraction, "Writing the patch…"), cancel);
    }
}
