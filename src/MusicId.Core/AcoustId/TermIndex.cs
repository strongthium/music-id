using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// For each of the 2^28 query terms, the docs that have it: the part of an index a lookup counts with. Three files:
/// <list type="bullet">
/// <item><c>terms.bin</c>: each term's docs as an Elias-Fano list, padded with 16 bytes;</item>
/// <item><c>counts.bin</c>: each term's list length as a varint, in blocks of 256 terms (an empty block takes nothing);</item>
/// <item><c>directory.bin</c>: for each block, where its counts start (bytes) and where its lists start (bits).</item>
/// </list>
/// The docs are numbered from 0 below <see cref="Universe"/>, which every list's size depends on.
/// </summary>
internal sealed unsafe class TermIndex : IDisposable
{
    /// <summary>Gets a term's key (its low 20 bits) and its docs.</summary>
    public delegate void ListVisitor(int key, ReadOnlySpan<int> docs);

    public const int TermBits = 28, BlockBits = 8, BucketBits = 8;
    public const int Blocks = 1 << (TermBits - BlockBits);
    public const int Buckets = 1 << BucketBits, KeyBits = TermBits - BucketBits;
    const int BlocksPerBucket = Blocks / Buckets;

    readonly MappedArray<long> directory;
    readonly MappedArray<byte> counts;
    readonly MappedArray<byte> terms;

    public TermIndex(string folder, long universe)
    {
        Universe = universe;
        directory = new MappedArray<long>(Path.Combine(folder, "directory.bin"));
        counts = new MappedArray<byte>(Path.Combine(folder, "counts.bin"));
        terms = new MappedArray<byte>(Path.Combine(folder, "terms.bin"));
        if (directory.Length != (Blocks + 1) * 2 || terms.Length < 16)
        {
            Dispose();
            throw new InvalidDataException($"The fingerprint index in {folder} is damaged.");
        }
    }

    public long Universe { get; }

    public long Bytes => directory.Bytes + counts.Bytes + terms.Bytes;

    public void Dispose()
    {
        directory.Dispose();
        counts.Dispose();
        terms.Dispose();
    }

    /// <summary>A query term's top 28 bits, as the index keeps it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Term(uint value) => value >> (32 - TermBits);

    [ThreadStatic] static int[]? listScratch;

    /// <summary>The docs that have a term (its top 28 bits). Good until the next call on this thread.</summary>
    public ReadOnlySpan<int> Postings(uint term)
    {
        int block = (int)(term >> BlockBits);
        long countsStart = directory[2 * block], countsEnd = directory[2 * block + 2];
        if (countsStart == countsEnd) return [];
        long bit = directory[2 * block + 1];
        long position = countsStart;
        int wanted = (int)(term & ((1 << BlockBits) - 1));
        int n = 0;
        for (int k = 0; k <= wanted; k++)
        {
            n = ReadCount(ref position);
            if (k < wanted) bit += EliasFano.Size(n, Universe);
        }
        if (n == 0) return [];
        var list = listScratch is { } scratch && scratch.Length >= n ? scratch : listScratch = new int[Math.Max(n, 1024)];
        fixed (byte* pointer = terms.Slice(0, 1))
            EliasFano.Read(pointer, bit, n, Universe, list);
        return list.AsSpan(0, n);
    }

    /// <summary>How many entries a bucket's lists hold in all, from their lengths alone.</summary>
    public long Entries(int bucket)
    {
        long entries = 0;
        long position = directory[2 * bucket * BlocksPerBucket], end = directory[2 * (bucket + 1) * BlocksPerBucket];
        while (position < end) entries += ReadCount(ref position);
        return entries;
    }

    int ReadCount(ref long position)
    {
        int n = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte b = counts[position++];
            n |= (b & 0x7F) << shift;
            if (b < 0x80) return n;
        }
    }

    /// <summary>Every list of one bucket (2^20 terms), in term order: <paramref name="list"/> gets each term's key (its low
    /// 20 bits) and docs.</summary>
    public void ReadBucket(int bucket, ListVisitor list)
    {
        var docs = new int[1024];
        fixed (byte* pointer = terms.Slice(0, 1))
            for (int block = bucket * BlocksPerBucket; block < (bucket + 1) * BlocksPerBucket; block++)
            {
                long position = directory[2 * block], end = directory[2 * block + 2];
                if (position == end) continue;
                long bit = directory[2 * block + 1];
                int key = (block - bucket * BlocksPerBucket) << BlockBits;
                for (int k = 0; k < 1 << BlockBits; k++, key++)
                {
                    int n = ReadCount(ref position);
                    if (n == 0) continue;
                    if (docs.Length < n) docs = new int[Math.Max(n, docs.Length * 2)];
                    EliasFano.Read(pointer, bit, n, Universe, docs);
                    list(key, docs.AsSpan(0, n));
                    bit += EliasFano.Size(n, Universe);
                }
            }
    }

    /// <summary>
    /// Writes a term index into <paramref name="output"/>, bucket by bucket (each the 2^20 terms that share their top 8
    /// bits). <paramref name="bucket"/> gives a bucket's entries, 6 bytes each, little-endian: the doc in the top 28 bits,
    /// the term's low 20 bits below, in any order. Buckets are asked for and encoded several at a time, and written in
    /// order. Returns how many entries there were.
    /// </summary>
    public static long Write(string output, long universe, Func<int, (byte[] Raw, int Entries)> bucket,
        Action<double>? progress, CancellationToken cancel)
    {
        if (universe > 1L << (48 - KeyBits)) throw new InvalidDataException("Too many fingerprints to index.");
        using var termsFile = new FileStream(Path.Combine(output, "terms.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using var countsFile = new FileStream(Path.Combine(output, "counts.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var dir = new long[(Blocks + 1) * 2];
        long termBytes = 0, countBytes = 0, entries = 0;
        int parallel = Math.Max(1, Math.Min(8, Environment.ProcessorCount));
        for (int first = 0; first < Buckets; first += parallel)
        {
            cancel.ThrowIfCancellationRequested();
            int count = Math.Min(parallel, Buckets - first);
            var encoded = new (byte[] Terms, byte[] Counts, long[] Directory, int Entries)[count];
            Parallel.For(0, count, new ParallelOptions { CancellationToken = cancel }, c =>
            {
                var (raw, n) = bucket(first + c);
                var (t, k, d) = EncodeBucket(raw, n, universe);
                encoded[c] = (t, k, d, n);
            });
            for (int c = 0; c < count; c++)
            {
                int b = first + c;
                var (t, k, d, n) = encoded[c];
                for (int i = 0; i < BlocksPerBucket; i++)
                {
                    int block = b * BlocksPerBucket + i;
                    dir[2 * block] = countBytes + d[2 * i];
                    dir[2 * block + 1] = termBytes * 8 + d[2 * i + 1];
                }
                termsFile.Write(t);
                countsFile.Write(k);
                termBytes += t.Length;
                countBytes += k.Length;
                entries += n;
            }
            encoded = null!;
            // Each wave leaves large buffers behind; collected now, they don't pile up into many gigabytes before the
            // runtime gets round to them.
            GC.Collect();
            progress?.Invoke((double)(first + count) / Buckets);
        }
        dir[2 * Blocks] = countBytes;
        dir[2 * Blocks + 1] = termBytes * 8;
        termsFile.Write(new byte[16]);
        Save(Path.Combine(output, "directory.bin"), dir.AsSpan());
        return entries;
    }

    static (byte[] Terms, byte[] Counts, long[] Directory) EncodeBucket(byte[] raw, int entries, long universe)
    {
        // Counting sort by key, then each key's docs in order.
        const int keys = 1 << KeyBits;
        var start = new int[keys + 1];
        for (int i = 0; i < entries; i++) start[Key(raw, i) + 1]++;
        for (int k = 0; k < keys; k++) start[k + 1] += start[k];
        var sorted = new int[entries];
        var next = (int[])start.Clone();
        for (int i = 0; i < entries; i++)
        {
            ulong value = Entry(raw, i);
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

    static int Key(byte[] raw, int i) => raw[i * 6] | (raw[i * 6 + 1] << 8) | ((raw[i * 6 + 2] & 0x0F) << 16);

    static ulong Entry(byte[] raw, int i)
    {
        int at = i * 6;
        return raw[at] | ((ulong)raw[at + 1] << 8) | ((ulong)raw[at + 2] << 16) | ((ulong)raw[at + 3] << 24) | ((ulong)raw[at + 4] << 32) | ((ulong)raw[at + 5] << 40);
    }

    /// <summary>Puts an entry (a doc and a term's low 20 bits) into a bucket's 6-byte form at <paramref name="i"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PutEntry(byte[] raw, int i, int doc, int key)
    {
        ulong value = ((ulong)(uint)doc << KeyBits) | (uint)key;
        int at = i * 6;
        for (int k = 0; k < 6; k++) raw[at + k] = (byte)(value >> (8 * k));
    }

    internal static void Save<T>(string path, ReadOnlySpan<T> records) where T : unmanaged
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        // In pieces: every fingerprint's doc record is more than 2 GB, past what one span of bytes can hold.
        int piece = (1 << 30) / Unsafe.SizeOf<T>();
        for (int at = 0; at < records.Length; at += piece) file.Write(MemoryMarshal.AsBytes(records.Slice(at, Math.Min(piece, records.Length - at))));
    }
}
