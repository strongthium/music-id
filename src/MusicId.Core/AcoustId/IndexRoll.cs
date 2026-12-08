using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Rolls a patch into a new index without writing the index's term lists again: the new index keeps them where they
/// are, and the patch's, as segments (<see cref="TermSegment"/>), and only its tables are written, by copying the
/// index's with the patch applied. Docs, tracks and links the patch replaced keep their numbers and stay in the files,
/// no longer searched (<c>dead.bin</c>, <c>dead-tracks.bin</c>). The tables a later patch needs are made from the old
/// ones and the patch's, and the AcoustID tracks are followed again from the replay. Nothing is held in memory but a
/// few arrays of one number per track or fingerprint.
/// </summary>
/// <remarks>
/// The newer segments are merged into one now and then, so that a lookup reads few: when there are more than
/// <see cref="MaxSegments"/>, or the newest is at least half the size of the one before it. That costs the time of the
/// segments merged, never the first one's: the index built in full is only written again by a full build.
/// </remarks>
internal static class IndexRoll
{
    public const int MaxSegments = 4;
    const int Piece = 1 << 20;

    /// <summary>
    /// Rolls the patch in <paramref name="patchFolder"/> into a new index of <paramref name="baseFolder"/>, written into
    /// <paramref name="output"/>, which is renamed to <paramref name="name"/> (below the same folder of indexes) once
    /// it's complete. Returns null when the patch can't be rolled in: made for another index or day, or of an older
    /// format, or not accounting for every fingerprint. Then the index has to be built in full.
    /// </summary>
    public static AcoustIdManifest? Build(string baseFolder, string patchFolder, AcoustIdReplay replay, string output, string name,
        Action<double, string>? progress, CancellationToken cancel)
    {
        var through = replay.Through ?? throw new InvalidOperationException("Nothing has been replayed yet.");
        var manifest = Read<AcoustIdManifest>(Path.Combine(baseFolder, AcoustIdManifest.FileName));
        var patch = Read<AcoustIdPatchManifest>(Path.Combine(patchFolder, AcoustIdPatchManifest.FileName));
        if (manifest is null || patch is null || !AcoustIdManifest.Readable(manifest.Format) || patch.Format != AcoustIdPatchManifest.CurrentFormat
            || patch.Through != through || patch.BaseThrough != manifest.Through || manifest.Codec != replay.Codec.Id || patch.Codec != replay.Codec.Id
            || !IndexTables.Has(baseFolder))
            return null;
        string baseName = Path.GetFileName(Path.TrimEndingDirectorySeparator(baseFolder));
        string patchName = baseName + "/" + Path.GetFileName(Path.TrimEndingDirectorySeparator(patchFolder));
        Directory.CreateDirectory(output);

        long baseDocs = manifest.AllDocs, baseTracks = manifest.AllIndexTracks, baseLinks = manifest.AllIndexLinks;
        if (baseDocs + patch.NewDocs >= int.MaxValue || baseTracks + patch.PatchTracks >= int.MaxValue || baseLinks + patch.PatchLinks >= uint.MaxValue)
            return null;
        var moved = ToDictionary(ReadRecords<KeyValue>(Path.Combine(patchFolder, "moved.bin")));
        var remap = ToDictionary(ReadRecords<KeyValue>(Path.Combine(patchFolder, "remap.bin")));
        var replaced = new HashSet<int>(ReadInts(Path.Combine(patchFolder, "replaced.bin")));
        var sources = ReadRecords<SourceLink>(Path.Combine(patchFolder, "sources.bin"));
        var loose = ReadInts(Path.Combine(patchFolder, "loose.bin"));
        var patchDead = ReadInts(Path.Combine(patchFolder, "dead.bin"));
        if (moved.Count != patch.MovedDocs || remap.Count != patch.RemappedTracks || patchDead.Length != patch.DeadDocs
            || loose.Length < 2 || loose.Length != 2 + loose[0] + loose[1])
            throw new InvalidDataException("The AcoustID patch's files don't match its manifest.");

        // Docs no longer searched: the index's and the patch's.
        var baseDead = manifest.DeadDocs > 0 ? ReadInts(Path.Combine(baseFolder, "dead.bin")) : [];
        var dead = baseDead.Concat(patchDead).Distinct().Order().ToArray();
        long allDocs = baseDocs + patch.NewDocs;
        var deadBits = new ulong[(allDocs + 63) / 64];
        foreach (var d in dead) deadBits[d >> 6] |= 1UL << (d & 63);
        bool IsDead(long d) => (deadBits[d >> 6] & (1UL << (int)(d & 63))) != 0;

        // docs.bin: the index's docs with the tracks the patch gives them, then the patch's; and for each fingerprint,
        // its doc.
        progress?.Invoke(0, "Rolling the patch into the fingerprint index: the docs…");
        var docOf = new int[Math.Max(replay.Fingerprints.Capacity, 1)];
        Array.Fill(docOf, -1);
        long live = 0;
        using (var to = Create(Path.Combine(output, "docs.bin")))
        {
            long at = 0;
            foreach (var (path, first) in new[] { (Path.Combine(baseFolder, "docs.bin"), 0L), (Path.Combine(patchFolder, "docs.bin"), baseDocs) })
            {
                foreach (var piece in Pieces<DocRecord>(path))
                {
                    var span = piece.Span;
                    for (int i = 0; i < span.Length; i++, at++)
                    {
                        if (IsDead(at)) continue;
                        ref var doc = ref span[i];
                        if (first == 0)
                            doc.Track = moved.TryGetValue((int)at, out var m) ? m : remap.TryGetValue(doc.Track, out var r) ? r : doc.Track;
                        if (doc.FingerprintId <= 0 || doc.FingerprintId >= docOf.Length || docOf[doc.FingerprintId] >= 0) return null;
                        docOf[doc.FingerprintId] = (int)at;
                        live++;
                    }
                    to.Write(MemoryMarshal.AsBytes(span));
                }
                if (at != (first == 0 ? baseDocs : allDocs)) throw new InvalidDataException("The AcoustID index's docs don't match its manifest.");
            }
        }
        // Every fingerprint kept is either searched or loose, as in an index built in full.
        if (live != patch.Docs) return null;
        cancel.ThrowIfCancellationRequested();

        // tracks.bin and links.bin: the index's, then the patch's, its links numbered after the index's.
        progress?.Invoke(0.3, "Rolling the patch into the fingerprint index: the AcoustIDs…");
        File.Copy(Path.Combine(baseFolder, "tracks.bin"), Path.Combine(output, "tracks.bin"));
        using (var to = new FileStream(Path.Combine(output, "tracks.bin"), FileMode.Append, FileAccess.Write, FileShare.None, 1 << 20))
            foreach (var piece in Pieces<IndexTrack>(Path.Combine(patchFolder, "tracks.bin")))
            {
                foreach (ref var track in piece.Span) track.FirstLink += (uint)baseLinks;
                to.Write(MemoryMarshal.AsBytes(piece.Span));
            }
        File.Copy(Path.Combine(baseFolder, "links.bin"), Path.Combine(output, "links.bin"));
        using (var to = new FileStream(Path.Combine(output, "links.bin"), FileMode.Append, FileAccess.Write, FileShare.None, 1 << 20))
            foreach (var piece in Pieces<IndexLink>(Path.Combine(patchFolder, "links.bin")))
                to.Write(MemoryMarshal.AsBytes(piece.Span));
        // tags.bin: the index's tags, then the patch's; none for an index or patch made before tags were kept.
        using (var to = Create(Path.Combine(output, IndexTables.TagsFile)))
        {
            foreach (var (folder, count) in new[] { (baseFolder, baseTracks), (patchFolder, patch.PatchTracks) })
            {
                var path = Path.Combine(folder, IndexTables.TagsFile);
                long written = 0;
                if (File.Exists(path) && new FileInfo(path).Length == count * Unsafe.SizeOf<TagRef>())
                    foreach (var piece in Pieces<TagRef>(path))
                    {
                        to.Write(MemoryMarshal.AsBytes(piece.Span));
                        written += piece.Length;
                    }
                var none = new TagRef[Math.Min(Piece, Math.Max(1, count))];
                for (; written < count; written += Math.Min(none.Length, count - written))
                    to.Write(MemoryMarshal.AsBytes(none.AsSpan(0, (int)Math.Min(none.Length, count - written))));
            }
        }
        var baseDeadTracks = manifest.DeadTracks > 0 ? ReadInts(Path.Combine(baseFolder, "dead-tracks.bin")) : [];
        var deadTracks = baseDeadTracks.Concat(remap.Keys).Distinct().Order().ToArray();
        long allTracks = baseTracks + patch.PatchTracks;
        cancel.ThrowIfCancellationRequested();

        // update-links.bin: the index's links before combining, but for the tracks the patch answered again, whose links
        // are the patch's now. Both are in the order of their tracks.
        progress?.Invoke(0.5, "Rolling the patch into the fingerprint index: the links…");
        using (var to = Create(Path.Combine(output, "update-links.bin")))
        {
            var buffer = new List<SourceLink>(Piece);
            int next = 0;
            foreach (var piece in Pieces<SourceLink>(Path.Combine(baseFolder, "update-links.bin")))
            {
                buffer.Clear();
                foreach (var source in piece.Span)
                {
                    while (next < sources.Length && sources[next].IndexTrack < source.IndexTrack) buffer.Add(sources[next++]);
                    if (!replaced.Contains(source.IndexTrack)) buffer.Add(source);
                }
                to.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(buffer)));
            }
            to.Write(MemoryMarshal.AsBytes(sources.AsSpan(next)));
        }
        cancel.ThrowIfCancellationRequested();

        // update-tracks.bin: every AcoustID track followed through merges to its root, and the index track that answers
        // for that root now. A root answered by a track of the patch has a later number than the one it replaced.
        progress?.Invoke(0.6, "Rolling the patch into the fingerprint index: following AcoustID's merges…");
        var tracks = replay.Tracks;
        long trackCount = tracks.Capacity, allAcoustIds = 0, merged = 0;
        var rootTrack = new int[Math.Max(trackCount, 1)];
        Array.Fill(rootTrack, -1);
        {
            int index = 0, d = 0;
            foreach (var piece in Pieces<IndexTrack>(Path.Combine(output, "tracks.bin")))
                foreach (ref readonly var track in piece.Span)
                {
                    if (d < deadTracks.Length && deadTracks[d] == index) d++;
                    else if (track.Id > 0 && track.Id < rootTrack.Length) rootTrack[track.Id] = index;
                    index++;
                }
            if (index != allTracks) throw new InvalidDataException("The AcoustID index's tracks don't match its manifest.");
        }
        var trackOf = new int[rootTrack.Length];
        for (int t = 0; t < trackCount; t++)
        {
            ref var track = ref tracks[t];
            if (track.Gid.Hi == 0 && track.Gid.Lo == 0) { trackOf[t] = -1; continue; }
            allAcoustIds++;
            if (track.NewId != 0) merged++;
            int root = IndexTables.Resolve(tracks, trackCount, t);
            trackOf[t] = root >= 0 ? rootTrack[root] : -1;
        }
        rootTrack = null!;
        long disabled = 0;
        for (long l = 0; l < replay.LinkCount; l++)
            if (replay.Links[l].Disabled != 0) disabled++;
        cancel.ThrowIfCancellationRequested();

        progress?.Invoke(0.8, "Rolling the patch into the fingerprint index: the tables for patches…");
        TermIndex.Save(Path.Combine(output, "update-tracks.bin"), trackOf.AsSpan());
        TermIndex.Save(Path.Combine(output, "update-docs.bin"), docOf.AsSpan());
        TermIndex.Save(Path.Combine(output, "update-loose.bin"), loose.AsSpan());
        File.WriteAllText(Path.Combine(output, IndexTables.UpdateFile),
            JsonSerializer.Serialize(new UpdateTables(UpdateTables.CurrentFormat, trackOf.Length, docOf.Length), AcoustIdReplay.Json.Options));
        TermIndex.Save(Path.Combine(output, "dead.bin"), dead.AsSpan());
        TermIndex.Save(Path.Combine(output, "dead-tracks.bin"), deadTracks.AsSpan());
        trackOf = null!;
        docOf = null!;

        // The term lists: the index's segments, then the patch's, the newest merged when there are too many.
        var segments = manifest.SegmentsOf(baseName).ToList();
        if (patch.NewDocs > 0) segments.Add(new TermSegment(patchName, baseDocs, patch.NewDocs));
        int merging = 1;
        for (long size = segments[^1].Docs; segments.Count - merging >= 2
             && (segments.Count - merging + 1 > MaxSegments || size * 2 >= segments[^(merging + 1)].Docs); merging++)
            size += segments[^(merging + 1)].Docs;
        long postings = manifest.Postings + patch.Postings;
        if (merging >= 2)
        {
            var parts = segments.GetRange(segments.Count - merging, merging);
            var into = new TermSegment($"{name}/segment-{parts[0].First}", parts[0].First, parts.Sum(s => s.Docs));
            var folder = Path.Combine(output, $"segment-{parts[0].First}");
            Directory.CreateDirectory(folder);
            long kept = MergeSegments(baseFolder, parts, into, folder, IsDead, fraction => progress?.Invoke(0.85 + 0.15 * fraction, "Rolling the patch into the fingerprint index: merging the newest term lists…"), cancel);
            long before = 0;
            foreach (var part in parts)
            {
                using var terms = new TermIndex(AcoustIdStore.SegmentFolder(baseFolder, part), part.Docs);
                for (int b = 0; b < TermIndex.Buckets; b++) before += terms.Entries(b);
            }
            postings -= before - kept;
            segments.RemoveRange(segments.Count - merging, merging);
            segments.Add(into);
        }

        long liveTracks = allTracks - deadTracks.Length, allLinks = baseLinks + patch.PatchLinks;
        var rolled = new AcoustIdManifest(AcoustIdManifest.CurrentFormat, manifest.Codec, through, DateTime.UtcNow,
            live, liveTracks, patch.Links, postings, live + loose[0], allAcoustIds, merged, replay.LinkCount, disabled,
            dead.Length, deadTracks.Length, allLinks - patch.Links, segments, manifest.TagsComplete && replay.TagsComplete);
        File.WriteAllText(Path.Combine(output, AcoustIdManifest.FileName), JsonSerializer.Serialize(rolled, AcoustIdReplay.Json.Options));
        return rolled;
    }

    /// <summary>Merges segments next to each other into one, leaving out docs no longer searched. Returns how many
    /// entries it kept.</summary>
    static long MergeSegments(string baseFolder, List<TermSegment> parts, TermSegment into, string output, Func<long, bool> isDead,
        Action<double> progress, CancellationToken cancel)
    {
        var opened = parts.Select(p => (Terms: new TermIndex(AcoustIdStore.SegmentFolder(baseFolder, p), p.Docs), Offset: p.First - into.First)).ToList();
        try
        {
            return TermIndex.Write(output, into.Docs, bucket =>
            {
                long size = 0;
                foreach (var (terms, _) in opened) size += terms.Entries(bucket);
                var raw = new byte[6 * size];
                int n = 0;
                foreach (var (terms, offset) in opened)
                    terms.ReadBucket(bucket, (key, docs) =>
                    {
                        foreach (var doc in docs)
                        {
                            long local = offset + doc;
                            if (!isDead(into.First + local)) TermIndex.PutEntry(raw, n++, (int)local, key);
                        }
                    });
                return (raw, n);
            }, progress, cancel);
        }
        finally
        {
            foreach (var (terms, _) in opened) terms.Dispose();
        }
    }

    static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), AcoustIdReplay.Json.Options); }
        catch (JsonException) { return null; }
    }

    static Dictionary<int, int> ToDictionary(KeyValue[] pairs)
    {
        var map = new Dictionary<int, int>(pairs.Length);
        foreach (var pair in pairs) map[pair.Key] = pair.Value;
        return map;
    }

    static FileStream Create(string path) => new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);

    /// <summary>A file of records, read whole.</summary>
    public static T[] ReadRecords<T>(string path) where T : unmanaged
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        int size = Unsafe.SizeOf<T>();
        if (file.Length % size != 0) throw new InvalidDataException($"{Path.GetFileName(path)} isn't a whole number of records.");
        var records = new T[file.Length / size];
        // In pieces: a span of bytes can't hold more than 2 GB.
        for (long at = 0; at < records.Length; at += Piece)
            file.ReadExactly(MemoryMarshal.AsBytes(records.AsSpan((int)at, (int)Math.Min(Piece, records.Length - at))));
        return records;
    }

    public static int[] ReadInts(string path) => ReadRecords<int>(path);

    /// <summary>A file of records, in pieces of up to a million, each good until the next.</summary>
    static IEnumerable<Memory<T>> Pieces<T>(string path) where T : unmanaged
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        int size = Unsafe.SizeOf<T>();
        if (file.Length % size != 0) throw new InvalidDataException($"{Path.GetFileName(path)} isn't a whole number of records.");
        var buffer = new T[Piece];
        for (long left = file.Length / size; left > 0;)
        {
            int n = (int)Math.Min(left, Piece);
            file.ReadExactly(MemoryMarshal.AsBytes(buffer.AsSpan(0, n)));
            left -= n;
            yield return buffer.AsMemory(0, n);
        }
    }
}
