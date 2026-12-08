using System.Runtime.InteropServices;
using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>What an index holds, in its <c>manifest.json</c>.</summary>
public sealed record AcoustIdManifest(
    int Format,
    string Codec,
    DateOnly Through,
    DateTime Built,
    long Docs,
    long Tracks,
    long Links,
    long Postings,
    long Fingerprints,
    long AllTracks,
    long MergedTracks,
    long AllLinks,
    long DisabledLinks)
{
    public const int CurrentFormat = 2;
    public const string FileName = "manifest.json";
}

/// <summary>
/// Builds the index the server searches, from the replay's tables: every fingerprint, under its AcoustID (after
/// merges), with the MusicBrainz recordings each AcoustID links to. An AcoustID without links is indexed too, so that a
/// lookup still finds it.
/// </summary>
/// <remarks>
/// Files:
/// <list type="bullet">
/// <item><c>docs.bin</c>: one <see cref="DocRecord"/> per indexed fingerprint, in AcoustID order (and by fingerprint
/// id within one);</item>
/// <item><c>tracks.bin</c>, <c>links.bin</c>: the AcoustIDs and the recordings they link to;</item>
/// <item><c>terms.bin</c>, <c>counts.bin</c>, <c>directory.bin</c>: the docs of every query term (<see cref="TermIndex"/>);</item>
/// <item><c>update-*.bin</c> and <c>update.json</c>: what a patch needs to bring the index up to date without reading
/// every table (<see cref="IndexTables"/>). The server doesn't read them.</item>
/// </list>
/// </remarks>
internal static class IndexBuilder
{
    const int ChunkDocs = 1 << 15;

    /// <summary>Builds an index of everything replayed, reading every fingerprint from the archive.</summary>
    public static AcoustIdManifest Build(AcoustIdReplay replay, string output, Action<double, string>? progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(output);
        var through = replay.Through ?? throw new InvalidOperationException("Nothing has been replayed yet.");
        var tables = IndexTables.Compute(replay, progress is null ? null : (f, m) => progress(0.1 * f, m));
        tables.Save(output);
        var docs = tables.Docs;
        var manifest = tables.Manifest(through, 0);
        tables = null;

        long postings = WriteTerms(docs, replay, output, progress, cancel);
        manifest = manifest with { Postings = postings };
        File.WriteAllText(Path.Combine(output, AcoustIdManifest.FileName), JsonSerializer.Serialize(manifest, AcoustIdReplay.Json.Options));
        return manifest;
    }

    /// <summary>
    /// Gives an index built before patches were possible the tables a patch needs (<c>update-*.bin</c>), when the replay
    /// is still where the index was built: they're made from the replay's tables, which have to give exactly the index's
    /// docs, tracks and links. Returns whether they were written.
    /// </summary>
    public static bool AddUpdateTables(AcoustIdReplay replay, string index, Action<double, string>? progress)
    {
        var tables = IndexTables.Compute(replay, progress);
        if (!SameAs(Path.Combine(index, "docs.bin"), tables.Docs)
            || !SameAs(Path.Combine(index, "tracks.bin"), tables.Tracks)
            || !SameAs(Path.Combine(index, "links.bin"), tables.Links))
            return false;
        tables.SaveUpdateTables(index);
        return true;
    }

    /// <summary>
    /// Folds a patch into a new index, as <see cref="Build"/> would build it from the replay, without reading the
    /// archive: the tables are made again from the replay's, and the term lists are those of the index in use and its
    /// patch, renumbered. Returns null when what's in use doesn't account for every fingerprint as the replay has it;
    /// then the index has to be built in full.
    /// </summary>
    public static AcoustIdManifest? Merge(AcoustIdReplay replay, AcoustIdStore current, string output, Action<double, string>? progress, CancellationToken cancel)
    {
        var through = replay.Through ?? throw new InvalidOperationException("Nothing has been replayed yet.");
        if (through != current.Manifest.Through) return null;
        Directory.CreateDirectory(output);
        var tables = IndexTables.Compute(replay, progress is null ? null : (f, m) => progress(0.2 * f, m));

        // Each live doc of what's in use, and where it goes in the new index. Every new doc has to have exactly one,
        // the same fingerprint at the same place in the archive, under the same AcoustID.
        progress?.Invoke(0.2, "Matching the patch to the index…");
        long total = current.Docs, baseDocs = current.BaseDocs;
        var map = new int[total];
        var taken = new bool[tables.Docs.Length];
        long live = 0;
        for (int d = 0; d < total; d++)
        {
            map[d] = -1;
            if (!current.IsLive(d)) continue;
            int id = current.FingerprintId(d);
            int n = id < tables.DocOf.Length ? tables.DocOf[id] : -1;
            if (n < 0 || taken[n] || tables.Docs[n].Location != current.Location(d)
                || tables.Tracks[tables.Docs[n].Track].Id != current.TrackId(current.Track(d)))
                return null;
            taken[n] = true;
            map[d] = n;
            live++;
        }
        if (live != tables.Docs.Length) return null;
        taken = null!;

        tables.Save(output);
        var manifest = tables.Manifest(through, 0);
        long universe = tables.Docs.Length;
        tables = null;
        GC.Collect();   // the tables are written: give their memory back before the lists need it

        var postings = TermIndex.Write(output, universe, bucket =>
        {
            // Sized once: the bucket's entries, those of docs no longer searched included.
            var raw = new byte[6 * (current.BaseTerms.Entries(bucket) + (current.PatchTerms?.Entries(bucket) ?? 0))];
            int n = 0;
            void Add(int key, ReadOnlySpan<int> docs, long offset)
            {
                foreach (var doc in docs)
                    if (map[offset + doc] is var to and >= 0) TermIndex.PutEntry(raw, n++, to, key);
            }
            current.BaseTerms.ReadBucket(bucket, (key, docs) => Add(key, docs, 0));
            current.PatchTerms?.ReadBucket(bucket, (key, docs) => Add(key, docs, baseDocs));
            return (raw, n);
        }, fraction => progress?.Invoke(0.25 + 0.75 * fraction, "Merging the patch into the fingerprint index…"), cancel);

        manifest = manifest with { Postings = postings };
        File.WriteAllText(Path.Combine(output, AcoustIdManifest.FileName), JsonSerializer.Serialize(manifest, AcoustIdReplay.Json.Options));
        return manifest;
    }

    static long WriteTerms(DocRecord[] docs, AcoustIdReplay replay, string output, Action<double, string>? progress, CancellationToken cancel)
    {
        var temp = Path.Combine(output, "tmp");
        Directory.CreateDirectory(temp);
        var bucketFiles = new FileStream[TermIndex.Buckets];
        try
        {
            for (int b = 0; b < TermIndex.Buckets; b++) bucketFiles[b] = new FileStream(Path.Combine(temp, $"{b:D3}.bin"), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);

            // Each doc's terms, sorted into buckets by their top bits. The docs are read in the order they're kept in the
            // archive, in large pieces, so that a hard disk reads it from start to end rather than seeking for each one;
            // the term index puts each term's docs back in order.
            var order = new int[docs.Length];
            {
                var locations = new ulong[docs.Length];
                for (int d = 0; d < docs.Length; d++) (order[d], locations[d]) = (d, docs[d].Location);
                Array.Sort(locations, order);
            }
            using (var archive = new ArchiveFiles(replay.ArchiveFolder, replay.Codec))
            {
                int chunks = (docs.Length + ChunkDocs - 1) / ChunkDocs, wave = Environment.ProcessorCount;
                for (int first = 0; first < chunks; first += wave)
                {
                    cancel.ThrowIfCancellationRequested();
                    int count = Math.Min(wave, chunks - first);
                    var results = new List<ulong>[count][];
                    Parallel.For(0, count, new ParallelOptions { CancellationToken = cancel }, c =>
                    {
                        int start = (first + c) * ChunkDocs, end = Math.Min(docs.Length, start + ChunkDocs);
                        results[c] = TermsOf(archive, docs, order, start, end, 0);
                    });
                    var bytes = new byte[6 * 4096];
                    foreach (var perBucket in results)
                        for (int b = 0; b < TermIndex.Buckets; b++)
                        {
                            var list = perBucket[b];
                            for (int i = 0; i < list.Count; i += 4096)
                            {
                                int n = Math.Min(4096, list.Count - i);
                                for (int j = 0; j < n; j++)
                                {
                                    ulong value = list[i + j];
                                    for (int k = 0; k < 6; k++) bytes[6 * j + k] = (byte)(value >> (8 * k));
                                }
                                bucketFiles[b].Write(bytes, 0, 6 * n);
                            }
                        }
                    progress?.Invoke(0.1 + 0.6 * (first + count) / chunks, $"Indexing fingerprints: {Math.Min(docs.Length, (long)(first + count) * ChunkDocs):N0} of {docs.Length:N0}…");
                }
            }

            // Each bucket's lists, in term order.
            return TermIndex.Write(output, docs.Length, b =>
            {
                var file = bucketFiles[b];
                file.Flush();
                var raw = new byte[file.Length];
                file.Position = 0;
                file.ReadExactly(raw);
                file.Dispose();
                File.Delete(file.Name);
                return (raw, raw.Length / 6);
            }, fraction => progress?.Invoke(0.7 + 0.3 * fraction, "Writing the fingerprint index…"), cancel);
        }
        finally
        {
            foreach (var file in bucketFiles) file?.Dispose();
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The terms of docs <c>order[start..end]</c>, read from the archive, as entries for each bucket: the doc
    /// (plus <paramref name="offset"/>) above the term's low 20 bits.</summary>
    internal static List<ulong>[] TermsOf(ArchiveFiles archive, DocRecord[] docs, int[] order, int start, int end, int offset)
    {
        var perBucket = new List<ulong>[TermIndex.Buckets];
        for (int b = 0; b < TermIndex.Buckets; b++) perBucket[b] = new List<ulong>(Math.Max(16, (end - start) / 2));
        var window = archive.NewWindow();
        var values = new uint[4096];
        Span<uint> terms = stackalloc uint[Matching.QueryLength];
        for (int p = start; p < end; p++)
        {
            int d = order[p];
            if (values.Length < docs[d].Count) values = new uint[docs[d].Count];
            var span = values.AsSpan(0, docs[d].Count);
            window.Read(docs[d].Location, span);
            int n = Matching.ExtractQuery(span, terms);
            for (int i = 0; i < n; i++)
            {
                uint term = TermIndex.Term(terms[i]);
                perBucket[term >> TermIndex.KeyBits].Add(((ulong)(uint)(d + offset) << TermIndex.KeyBits) | (term & ((1u << TermIndex.KeyBits) - 1)));
            }
        }
        return perBucket;
    }

    /// <summary>Whether a file holds exactly these records.</summary>
    static bool SameAs<T>(string path, T[] records) where T : unmanaged
    {
        long expected = (long)records.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        if (!File.Exists(path) || new FileInfo(path).Length != expected) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20);
        var buffer = new byte[16 << 20];
        int piece = buffer.Length / System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        for (int at = 0; at < records.Length; at += piece)
        {
            var want = MemoryMarshal.AsBytes(records.AsSpan(at, Math.Min(piece, records.Length - at)));
            file.ReadExactly(buffer, 0, want.Length);
            if (!want.SequenceEqual(buffer.AsSpan(0, want.Length))) return false;
        }
        return true;
    }
}

/// <summary>
/// The tables of an index, made from the replay's: everything but the term lists. Besides the files the server reads,
/// it keeps what a patch needs to find what a change touches without reading every table:
/// <list type="bullet">
/// <item><c>update-tracks.bin</c>: for every AcoustID track id, the index track it resolved to, or -1;</item>
/// <item><c>update-docs.bin</c>: for every fingerprint id, its doc, or -1;</item>
/// <item><c>update-links.bin</c>: every enabled link, by index track, before they were combined (<see cref="SourceLink"/>);</item>
/// <item><c>update-loose.bin</c>: the fingerprints kept but not indexed, and the enabled links not counted, because
/// they name no track or a track that resolves to nothing yet: a patch looks at them again;</item>
/// <item><c>update.json</c>: written last, saying they're there.</item>
/// </list>
/// </summary>
internal sealed class IndexTables
{
    public const string UpdateFile = "update.json";

    public required IndexTrack[] Tracks { get; init; }
    public required IndexLink[] Links { get; init; }
    public required DocRecord[] Docs { get; init; }
    public required int[] TrackOf { get; init; }
    public required int[] DocOf { get; init; }
    public required SourceLink[] Sources { get; init; }
    public required int[] LooseFingerprints { get; init; }
    public required int[] LooseLinks { get; init; }
    public required string Codec { get; init; }
    public long Fingerprints, AllTracks, MergedTracks, AllLinks, DisabledLinks;

    /// <summary>The track a track resolves to after merges, or -1 when it resolves to none (a track not seen yet, or a
    /// merge into one). A merge chain longer than 100 is taken to be a loop and stops there.</summary>
    public static int Resolve(RecordFile<TrackState> tracks, long trackCount, int t)
    {
        if (t <= 0 || t >= trackCount) return -1;
        ref var track = ref tracks[t];
        if (track.Gid.Hi == 0 && track.Gid.Lo == 0) return -1;
        int r = t;
        for (int hops = 0; hops < 100 && r > 0 && r < trackCount && tracks[r].NewId != 0; hops++) r = tracks[r].NewId;
        return r > 0 && r < trackCount && (tracks[r].Gid.Hi | tracks[r].Gid.Lo) != 0 ? r : -1;
    }

    public AcoustIdManifest Manifest(DateOnly through, long postings) =>
        new(AcoustIdManifest.CurrentFormat, Codec, through, DateTime.UtcNow,
            Docs.Length, Tracks.Length, Links.Length, postings, Fingerprints, AllTracks, MergedTracks, AllLinks, DisabledLinks);

    public static IndexTables Compute(AcoustIdReplay replay, Action<double, string>? progress)
    {
        var tracks = replay.Tracks;
        var fingerprints = replay.Fingerprints;
        var links = replay.Links;

        progress?.Invoke(0, "Following AcoustID's merges…");
        long trackCount = tracks.Capacity, allTracks = 0, merged = 0;
        var root = new int[trackCount];
        for (int t = 0; t < trackCount; t++)
        {
            ref var track = ref tracks[t];
            if (track.Gid.Hi == 0 && track.Gid.Lo == 0) { root[t] = -1; continue; }
            allTracks++;
            if (track.NewId != 0) merged++;
            root[t] = Resolve(tracks, trackCount, t);
        }

        // Enabled links, moved to the track they were merged into and combined there.
        progress?.Invoke(0.2, "Gathering the links to MusicBrainz…");
        long allLinks = replay.LinkCount, disabled = 0;
        var enabled = new List<(int Root, ulong Hi, ulong Lo, int Track, int Count)>((int)Math.Min(allLinks, int.MaxValue));
        var looseLinks = new List<int>();
        for (int i = 0; i < allLinks; i++)
        {
            ref var link = ref links[i];
            if (link.Disabled != 0) { disabled++; continue; }
            if (link.Track <= 0 || link.Track >= trackCount || root[link.Track] < 0) { looseLinks.Add(i); continue; }
            enabled.Add((root[link.Track], link.Mbid.Hi, link.Mbid.Lo, link.Track, link.SubmissionCount));
        }
        var linkSpan = CollectionsMarshal.AsSpan(enabled);
        linkSpan.Sort((a, b) => a.Root != b.Root ? a.Root.CompareTo(b.Root) : a.Hi != b.Hi ? a.Hi.CompareTo(b.Hi) : a.Lo != b.Lo ? a.Lo.CompareTo(b.Lo) : a.Track.CompareTo(b.Track));

        // Every fingerprint, under the track it was merged into, in track order: whether or not the track links to
        // MusicBrainz, so that a lookup still finds its AcoustID.
        progress?.Invoke(0.5, "Choosing the fingerprints…");
        long fingerprintCount = 0;
        var keys = new List<long>();
        var looseFingerprints = new List<int>();
        for (int id = 1; id < fingerprints.Capacity; id++)
        {
            ref var state = ref fingerprints[id];
            if (state.Location == 0) continue;
            fingerprintCount++;
            int r = state.Track > 0 && state.Track < trackCount ? root[state.Track] : -1;
            if (r >= 0) keys.Add(((long)r << 32) | (uint)id);
            else looseFingerprints.Add(id);
        }
        CollectionsMarshal.AsSpan(keys).Sort();
        if (keys.Count >= 1 << (48 - TermIndex.KeyBits)) throw new InvalidDataException("Too many fingerprints to index.");

        // The tracks with fingerprints or links, in track order, each with its links combined.
        progress?.Invoke(0.8, "Combining the links…");
        var trackIndex = new int[trackCount];
        Array.Fill(trackIndex, -1);
        var indexTracks = new List<IndexTrack>();
        var indexLinks = new List<IndexLink>();
        var sources = new SourceLink[linkSpan.Length];
        for (int i = 0, k = 0; i < linkSpan.Length || k < keys.Count;)
        {
            int r = Math.Min(i < linkSpan.Length ? linkSpan[i].Root : int.MaxValue, k < keys.Count ? (int)(keys[k] >> 32) : int.MaxValue);
            int index = indexTracks.Count;
            trackIndex[r] = index;
            var first = (uint)indexLinks.Count;
            while (i < linkSpan.Length && linkSpan[i].Root == r)
            {
                var (_, hi, lo, _, _) = linkSpan[i];
                long sum = 0;
                for (; i < linkSpan.Length && linkSpan[i].Root == r && linkSpan[i].Hi == hi && linkSpan[i].Lo == lo; i++)
                {
                    sum += linkSpan[i].Count;
                    sources[i] = new SourceLink { IndexTrack = index, Track = linkSpan[i].Track, Mbid = new(hi, lo), SubmissionCount = linkSpan[i].Count };
                }
                indexLinks.Add(new IndexLink { Mbid = new(hi, lo), SubmissionCount = (int)Math.Min(sum, int.MaxValue) });
            }
            while (k < keys.Count && (int)(keys[k] >> 32) == r) k++;
            indexTracks.Add(new IndexTrack { Gid = tracks[r].Gid, Id = r, FirstLink = first, LinkCount = (int)(indexLinks.Count - first) });
        }
        enabled = null!;

        // root becomes, for every track, the index track it resolves to.
        for (int t = 0; t < trackCount; t++)
            root[t] = root[t] >= 0 ? trackIndex[root[t]] : -1;
        trackIndex = null!;

        var docs = new DocRecord[keys.Count];
        var docOf = new int[fingerprints.Capacity];
        Array.Fill(docOf, -1);
        for (int d = 0; d < docs.Length; d++)
        {
            int id = (int)(keys[d] & 0xFFFFFFFF);
            ref var state = ref fingerprints[id];
            docs[d] = new DocRecord { Location = state.Location, FingerprintId = id, Track = root[(int)(keys[d] >> 32)], Length = state.Length, Count = state.Count };
            docOf[id] = d;
        }

        return new IndexTables
        {
            Tracks = indexTracks.ToArray(), Links = indexLinks.ToArray(), Docs = docs,
            TrackOf = root, DocOf = docOf, Sources = sources, Codec = replay.Codec.Id,
            LooseFingerprints = looseFingerprints.ToArray(), LooseLinks = looseLinks.ToArray(),
            Fingerprints = fingerprintCount, AllTracks = allTracks, MergedTracks = merged, AllLinks = allLinks, DisabledLinks = disabled,
        };
    }

    /// <summary>Writes the tables the server reads, then those a patch needs.</summary>
    public void Save(string folder)
    {
        TermIndex.Save(Path.Combine(folder, "tracks.bin"), Tracks.AsSpan());
        TermIndex.Save(Path.Combine(folder, "links.bin"), Links.AsSpan());
        TermIndex.Save(Path.Combine(folder, "docs.bin"), Docs.AsSpan());
        SaveUpdateTables(folder);
    }

    public void SaveUpdateTables(string folder)
    {
        TermIndex.Save(Path.Combine(folder, "update-tracks.bin"), TrackOf.AsSpan());
        TermIndex.Save(Path.Combine(folder, "update-docs.bin"), DocOf.AsSpan());
        TermIndex.Save(Path.Combine(folder, "update-links.bin"), Sources.AsSpan());
        var loose = new int[2 + LooseFingerprints.Length + LooseLinks.Length];
        loose[0] = LooseFingerprints.Length;
        loose[1] = LooseLinks.Length;
        LooseFingerprints.CopyTo(loose, 2);
        LooseLinks.CopyTo(loose, 2 + LooseFingerprints.Length);
        TermIndex.Save(Path.Combine(folder, "update-loose.bin"), loose.AsSpan());
        File.WriteAllText(Path.Combine(folder, UpdateFile), JsonSerializer.Serialize(new UpdateTables(UpdateTables.CurrentFormat, TrackOf.Length, DocOf.Length), AcoustIdReplay.Json.Options));
    }

    /// <summary>Whether an index has the tables a patch needs, in this format.</summary>
    public static bool Has(string folder)
    {
        var path = Path.Combine(folder, UpdateFile);
        if (!File.Exists(path)) return false;
        try { return JsonSerializer.Deserialize<UpdateTables>(File.ReadAllText(path), AcoustIdReplay.Json.Options)?.Format == UpdateTables.CurrentFormat; }
        catch (JsonException) { return false; }
    }
}

/// <summary>What <c>update.json</c> says: the format of the update tables, and how many tracks and fingerprints they
/// cover.</summary>
internal sealed record UpdateTables(int Format, long Tracks, long Fingerprints)
{
    public const int CurrentFormat = 1;
}
