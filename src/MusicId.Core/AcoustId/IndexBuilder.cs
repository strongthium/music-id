using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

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
/// <item><c>terms.bin</c>: for each of the 2^28 query terms, the docs that have it, as Elias-Fano lists, padded with 16
/// bytes;</item>
/// <item><c>counts.bin</c>: each term's list length as a varint, in blocks of 256 terms (an empty block takes nothing);</item>
/// <item><c>directory.bin</c>: for each block, where its counts start (bytes) and where its lists start (bits).</item>
/// </list>
/// </remarks>
internal static class IndexBuilder
{
    public const int TermBits = 28, BlockBits = 8, BucketBits = 8;
    public const int Blocks = 1 << (TermBits - BlockBits);
    const int Buckets = 1 << BucketBits, KeyBits = TermBits - BucketBits;
    const int ChunkDocs = 1 << 15;

    public static AcoustIdManifest Build(AcoustIdReplay replay, string output, Action<double, string>? progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(output);
        var through = replay.Through ?? throw new InvalidOperationException("Nothing has been replayed yet.");
        var tracks = replay.Tracks;
        var fingerprints = replay.Fingerprints;
        var links = replay.Links;

        // Tracks after merges. A merge chain longer than 100 is taken to be a loop and stops there.
        progress?.Invoke(0, "Following AcoustID's merges…");
        long trackCount = tracks.Capacity, allTracks = 0, merged = 0;
        var root = new int[trackCount];
        for (int t = 0; t < trackCount; t++)
        {
            ref var track = ref tracks[t];
            if (track.Gid.Hi == 0 && track.Gid.Lo == 0) { root[t] = -1; continue; }
            allTracks++;
            if (track.NewId != 0) merged++;
            int r = t;
            for (int hops = 0; hops < 100 && r < trackCount && tracks[r].NewId != 0; hops++) r = tracks[r].NewId;
            root[t] = r < trackCount && (tracks[r].Gid.Hi | tracks[r].Gid.Lo) != 0 ? r : -1;
        }

        // Enabled links, moved to the track they were merged into and combined there.
        progress?.Invoke(0.02, "Gathering the links to MusicBrainz…");
        long allLinks = replay.LinkCount, disabled = 0;
        var enabled = new List<(int Root, ulong Hi, ulong Lo, int Count)>((int)Math.Min(allLinks, int.MaxValue));
        for (long i = 0; i < allLinks; i++)
        {
            ref var link = ref links[i];
            if (link.Disabled != 0) { disabled++; continue; }
            if (link.Track <= 0 || link.Track >= trackCount || root[link.Track] < 0) continue;
            enabled.Add((root[link.Track], link.Mbid.Hi, link.Mbid.Lo, link.SubmissionCount));
        }
        var linkSpan = CollectionsMarshal.AsSpan(enabled);
        linkSpan.Sort((a, b) => a.Root != b.Root ? a.Root.CompareTo(b.Root) : a.Hi != b.Hi ? a.Hi.CompareTo(b.Hi) : a.Lo.CompareTo(b.Lo));

        // Every fingerprint, under the track it was merged into, in track order: whether or not the track links to
        // MusicBrainz, so that a lookup still finds its AcoustID.
        progress?.Invoke(0.05, "Choosing the fingerprints…");
        long fingerprintCount = 0;
        var keys = new List<long>();
        for (long id = 1; id < fingerprints.Capacity; id++)
        {
            ref var state = ref fingerprints[id];
            if (state.Location == 0) continue;
            fingerprintCount++;
            if (state.Track <= 0 || state.Track >= trackCount) continue;
            int r = root[state.Track];
            if (r >= 0) keys.Add(((long)r << 32) | id);
        }
        CollectionsMarshal.AsSpan(keys).Sort();
        if (keys.Count >= 1 << (48 - KeyBits)) throw new InvalidDataException("Too many fingerprints to index.");

        // The tracks with fingerprints or links, in track order, each with its links combined.
        var trackIndex = new int[trackCount];
        Array.Fill(trackIndex, -1);
        var indexTracks = new List<IndexTrack>();
        var indexLinks = new List<IndexLink>();
        for (int i = 0, k = 0; i < linkSpan.Length || k < keys.Count;)
        {
            int r = Math.Min(i < linkSpan.Length ? linkSpan[i].Root : int.MaxValue, k < keys.Count ? (int)(keys[k] >> 32) : int.MaxValue);
            trackIndex[r] = indexTracks.Count;
            var first = (uint)indexLinks.Count;
            while (i < linkSpan.Length && linkSpan[i].Root == r)
            {
                var (_, hi, lo, count) = linkSpan[i];
                long sum = 0;
                for (; i < linkSpan.Length && linkSpan[i].Root == r && linkSpan[i].Hi == hi && linkSpan[i].Lo == lo; i++) sum += linkSpan[i].Count;
                indexLinks.Add(new IndexLink { Mbid = new(hi, lo), SubmissionCount = (int)Math.Min(sum, int.MaxValue) });
            }
            while (k < keys.Count && (int)(keys[k] >> 32) == r) k++;
            indexTracks.Add(new IndexTrack { Gid = tracks[r].Gid, Id = r, FirstLink = first, LinkCount = (int)(indexLinks.Count - first) });
        }
        enabled = null!;
        Save(Path.Combine(output, "tracks.bin"), CollectionsMarshal.AsSpan(indexTracks));
        Save(Path.Combine(output, "links.bin"), CollectionsMarshal.AsSpan(indexLinks));

        var docs = new DocRecord[keys.Count];
        for (int d = 0; d < docs.Length; d++)
        {
            int id = (int)(keys[d] & 0xFFFFFFFF);
            ref var state = ref fingerprints[id];
            docs[d] = new DocRecord { Location = state.Location, FingerprintId = id, Track = trackIndex[(int)(keys[d] >> 32)], Length = state.Length, Count = state.Count };
        }
        keys = null!;
        Save(Path.Combine(output, "docs.bin"), docs);

        long postings = WriteTerms(docs, replay, output, progress, cancel);

        var manifest = new AcoustIdManifest(AcoustIdManifest.CurrentFormat, replay.Codec.Id, through, DateTime.UtcNow,
            docs.Length, indexTracks.Count, indexLinks.Count, postings, fingerprintCount, allTracks, merged, allLinks, disabled);
        File.WriteAllText(Path.Combine(output, AcoustIdManifest.FileName), JsonSerializer.Serialize(manifest, AcoustIdReplay.Json.Options));
        return manifest;
    }

    static long WriteTerms(DocRecord[] docs, AcoustIdReplay replay, string output, Action<double, string>? progress, CancellationToken cancel)
    {
        var temp = Path.Combine(output, "tmp");
        Directory.CreateDirectory(temp);
        var bucketFiles = new FileStream[Buckets];
        long postings = 0;
        try
        {
            for (int b = 0; b < Buckets; b++) bucketFiles[b] = new FileStream(Path.Combine(temp, $"{b:D3}.bin"), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);

            // Each doc's terms, sorted into buckets by their top bits. The docs are read in the order they're kept in the
            // archive, in large pieces, so that a hard disk reads it from start to end rather than seeking for each one;
            // EncodeBucket puts each term's docs back in order.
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
                        var perBucket = new List<ulong>[Buckets];
                        for (int b = 0; b < Buckets; b++) perBucket[b] = new List<ulong>(ChunkDocs / 2);
                        var window = archive.NewWindow();
                        var values = new uint[4096];
                        Span<uint> terms = stackalloc uint[Matching.QueryLength];
                        int start = (first + c) * ChunkDocs, end = Math.Min(docs.Length, start + ChunkDocs);
                        for (int p = start; p < end; p++)
                        {
                            int d = order[p];
                            if (values.Length < docs[d].Count) values = new uint[docs[d].Count];
                            var span = values.AsSpan(0, docs[d].Count);
                            window.Read(docs[d].Location, span);
                            int n = Matching.ExtractQuery(span, terms);
                            for (int i = 0; i < n; i++)
                            {
                                uint term = terms[i] >> (32 - TermBits);
                                perBucket[term >> KeyBits].Add(((ulong)(uint)d << KeyBits) | (term & ((1u << KeyBits) - 1)));
                            }
                        }
                        results[c] = perBucket;
                    });
                    var bytes = new byte[6 * 4096];
                    foreach (var perBucket in results)
                        for (int b = 0; b < Buckets; b++)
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
                            postings += list.Count;
                        }
                    progress?.Invoke(0.1 + 0.6 * (first + count) / chunks, $"Indexing fingerprints: {Math.Min(docs.Length, (long)(first + count) * ChunkDocs):N0} of {docs.Length:N0}…");
                }
            }

            // Each bucket's lists, in term order. Buckets are encoded in parallel, each starting on a whole byte, and
            // written in order.
            using var termsFile = new FileStream(Path.Combine(output, "terms.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            using var countsFile = new FileStream(Path.Combine(output, "counts.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            var directory = new long[(Blocks + 1) * 2];
            long termBytes = 0, countBytes = 0;
            int parallel = Math.Max(1, Math.Min(8, Environment.ProcessorCount));
            for (int first = 0; first < Buckets; first += parallel)
            {
                cancel.ThrowIfCancellationRequested();
                int count = Math.Min(parallel, Buckets - first);
                var encoded = new (byte[] Terms, byte[] Counts, long[] Directory)[count];
                Parallel.For(0, count, new ParallelOptions { CancellationToken = cancel }, c =>
                    encoded[c] = EncodeBucket(bucketFiles[first + c], docs.Length));
                for (int c = 0; c < count; c++)
                {
                    int b = first + c;
                    var (terms, counts, dir) = encoded[c];
                    int blocksPerBucket = Blocks / Buckets;
                    for (int k = 0; k < blocksPerBucket; k++)
                    {
                        int block = b * blocksPerBucket + k;
                        directory[2 * block] = countBytes + dir[2 * k];
                        directory[2 * block + 1] = termBytes * 8 + dir[2 * k + 1];
                    }
                    termsFile.Write(terms);
                    countsFile.Write(counts);
                    termBytes += terms.Length;
                    countBytes += counts.Length;
                    bucketFiles[b].Dispose();
                    File.Delete(bucketFiles[b].Name);
                }
                progress?.Invoke(0.7 + 0.3 * (first + count) / Buckets, "Writing the fingerprint index…");
            }
            directory[2 * Blocks] = countBytes;
            directory[2 * Blocks + 1] = termBytes * 8;
            termsFile.Write(new byte[16]);
            Save(Path.Combine(output, "directory.bin"), directory.AsSpan());
            return postings;
        }
        finally
        {
            foreach (var file in bucketFiles) file?.Dispose();
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    static (byte[] Terms, byte[] Counts, long[] Directory) EncodeBucket(FileStream file, long universe)
    {
        file.Flush();
        var raw = new byte[file.Length];
        file.Position = 0;
        file.ReadExactly(raw);
        int entries = raw.Length / 6;

        // Counting sort by key, then each key's docs in order (they were read in archive order).
        const int keys = 1 << KeyBits;
        var start = new int[keys + 1];
        for (int i = 0; i < entries; i++) start[Key(raw, i) + 1]++;
        for (int k = 0; k < keys; k++) start[k + 1] += start[k];
        var sorted = new int[entries];
        var next = (int[])start.Clone();
        for (int i = 0; i < entries; i++)
        {
            int at = i * 6;
            ulong value = raw[at] | ((ulong)raw[at + 1] << 8) | ((ulong)raw[at + 2] << 16) | ((ulong)raw[at + 3] << 24) | ((ulong)raw[at + 4] << 32) | ((ulong)raw[at + 5] << 40);
            sorted[next[(int)(value & (keys - 1))]++] = (int)(value >> KeyBits);
        }
        for (int k = 0; k < keys; k++)
            if (start[k + 1] - start[k] > 1) sorted.AsSpan(start[k], start[k + 1] - start[k]).Sort();

        const int blockTerms = 1 << BlockBits;
        var bits = new BitWriter();
        var counts = new List<byte>();
        var dir = new long[keys / blockTerms * 2];
        for (int block = 0; block < keys / blockTerms; block++)
        {
            dir[2 * block] = counts.Count;
            dir[2 * block + 1] = bits.Position;
            int k0 = block * blockTerms;
            if (start[k0 + blockTerms] == start[k0]) continue;   // an empty block has no counts
            for (int k = k0; k < k0 + blockTerms; k++)
            {
                int n = start[k + 1] - start[k];
                for (uint v = (uint)n; ; v >>= 7)
                {
                    if (v < 0x80) { counts.Add((byte)v); break; }
                    counts.Add((byte)(v | 0x80));
                }
                EliasFano.Write(bits, sorted.AsSpan(start[k], n), universe);
            }
        }
        return (bits.Finish().ToArray(), counts.ToArray(), dir);
    }

    static int Key(byte[] raw, int i) => (raw[i * 6] | (raw[i * 6 + 1] << 8) | ((raw[i * 6 + 2] & 0x0F) << 16));

    static void Save<T>(string path, ReadOnlySpan<T> records) where T : unmanaged
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        // In pieces: every fingerprint's doc record is more than 2 GB, past what one span of bytes can hold.
        int piece = (1 << 30) / Unsafe.SizeOf<T>();
        for (int at = 0; at < records.Length; at += piece) file.Write(MemoryMarshal.AsBytes(records.Slice(at, Math.Min(piece, records.Length - at))));
    }
}
