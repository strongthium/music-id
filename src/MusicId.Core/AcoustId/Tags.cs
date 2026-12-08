using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Strongthium.MusicId.AcoustId;

/// <summary>Tags someone sent with a fingerprint (AcoustID's <c>meta</c>): what their own files said, exactly as sent.
/// Nobody checks them. What wasn't sent is null.</summary>
public sealed record SubmittedTags(string? Title, string? Artist, string? Album, string? AlbumArtist, long? Track, long? Disc, long? Year)
{
    /// <summary>How many submissions gave these tags for the AcoustID; set when the tags are given for one.</summary>
    public int Submissions { get; init; }
}

/// <summary>An AcoustID's best tags, as the replay keeps them by AcoustID's track id: the <c>meta</c> row given most
/// often with its fingerprints, and how often. Ties go to the older row (the lower id), so the order rows come in
/// doesn't matter.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TrackTags
{
    public int Meta;
    public int Count;

    /// <summary>Whether a <c>track_meta</c> row giving <paramref name="count"/> for <paramref name="meta"/> makes it the
    /// best: a row for the same meta only ever raises its count.</summary>
    public readonly bool BeatenBy(int meta, int count) =>
        meta == Meta ? count > Count : count > Count || (count == Count && (Meta == 0 || meta < Meta));
}

/// <summary>A <c>track_meta</c> row as the replay keeps every one, in the order they came (<c>state/track-meta.bin</c>):
/// a later row for the same pair only raises its count.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TrackMetaRecord
{
    public int Track;
    public int Meta;
    public int Count;
    public uint Created;
    public uint Updated;
}

/// <summary>An index track's tags: where they are in the tag archive (0 for none), and how often they were given.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TagRef
{
    public ulong Location;
    public int Count;
}

/// <summary>
/// The text of every <c>meta</c> row, in segment files that are only ever appended to (<c>tags/tags-00001.dat</c> …),
/// in blocks of about 64 KB compressed with Brotli: a block holds hundreds of rows, which share their artists and
/// albums. A row is found by its location: segment, block offset, and its place in the block, in one number.
/// </summary>
public static class TagArchive
{
    public const int BlockBytes = 64 << 10;

    /// <summary>In a block's length: its rows end with the row's creation time. Blocks of music-id 1.0.0.3 don't.</summary>
    public const int WithCreated = 1 << 30;
    public const long SegmentLimit = 1L << 31;

    public static ulong Location(int segment, long offset, int index) => ((ulong)segment << 48) | ((ulong)offset << 16) | (uint)index;

    public static (int Segment, long Offset, int Index) Split(ulong location) =>
        ((int)(location >> 48), (long)((location >> 16) & 0xFFFFFFFF), (int)(location & 0xFFFF));

    public static string SegmentPath(string folder, int segment) =>
        Path.Combine(folder, "tags-" + segment.ToString("D5", CultureInfo.InvariantCulture) + ".dat");

    public static IEnumerable<int> Segments(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "tags-*.dat")
                .Select(file => int.TryParse(Path.GetFileNameWithoutExtension(file)[5..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .Where(n => n > 0).Order()
            : [];

    internal static void Encode(ArrayBufferWriter<byte> into, in SubmittedTags tags, uint created)
    {
        foreach (var text in (ReadOnlySpan<string?>)[tags.Title, tags.Artist, tags.Album, tags.AlbumArtist])
        {
            int length = text is null ? 0 : Encoding.UTF8.GetByteCount(text) + 1;
            Varint(into, (uint)length);
            if (length > 0) into.Advance(Encoding.UTF8.GetBytes(text, into.GetSpan(length - 1)));
        }
        // A number as given, zigzagged, plus one: 0 is one that wasn't sent.
        foreach (var number in (ReadOnlySpan<long?>)[tags.Track, tags.Disc, tags.Year])
            Varint(into, number is { } n ? ((ulong)(n << 1) ^ (ulong)(n >> 63)) + 1 : 0);
        Varint(into, created);
    }

    static void Varint(ArrayBufferWriter<byte> into, ulong value)
    {
        var span = into.GetSpan(10);
        int n = 0;
        for (; value >= 0x80; value >>= 7) span[n++] = (byte)(value | 0x80);
        span[n++] = (byte)value;
        into.Advance(n);
    }

    internal static SubmittedTags Decode(ReadOnlySpan<byte> block, int index, bool withCreated, out uint created)
    {
        int at = 0;
        for (int i = 0; i < index; i++) Skip(block, ref at, withCreated);
        var texts = new string?[4];
        for (int i = 0; i < 4; i++)
        {
            int length = (int)Read(block, ref at);
            texts[i] = length == 0 ? null : Encoding.UTF8.GetString(block.Slice(at, length - 1));
            at += Math.Max(0, length - 1);
        }
        // Blocks of 1.0.0.3 (without creation times) kept numbers above 0 as they were, and 0 for none.
        var numbers = new long?[3];
        for (int i = 0; i < 3; i++)
        {
            ulong value = Read(block, ref at);
            numbers[i] = value == 0 ? null : withCreated ? (long)((value - 1) >> 1) ^ -(long)((value - 1) & 1) : (long)value;
        }
        created = withCreated ? (uint)Read(block, ref at) : 0;
        return new SubmittedTags(texts[0], texts[1], texts[2], texts[3], numbers[0], numbers[1], numbers[2]);
    }

    static void Skip(ReadOnlySpan<byte> block, ref int at, bool withCreated)
    {
        for (int i = 0; i < 4; i++)
        {
            int length = (int)Read(block, ref at);
            at += Math.Max(0, length - 1);
        }
        for (int i = withCreated ? 0 : 1; i < 4; i++) Read(block, ref at);
    }

    static ulong Read(ReadOnlySpan<byte> block, ref int at)
    {
        ulong value = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (at >= block.Length || shift > 63) throw new InvalidDataException("A block of submitted tags is damaged.");
            byte b = block[at++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
        }
    }
}

/// <summary>
/// Appends rows to the tag archive. A row's location is known once its block is written, which <see cref="Flush"/>
/// does, or adding a row that fills it: then <c>written</c> gets each meta id and its location. It goes on with the
/// segment and length the replay last saved (<see cref="Segment"/>, <see cref="Length"/>), dropping any block written
/// after that save: the replay adds those rows again, and their locations with them.
/// </summary>
internal sealed class TagArchiveWriter(string folder, int savedSegment, long savedLength, Action<int, ulong> written) : IDisposable
{
    readonly ArrayBufferWriter<byte> block = new(TagArchive.BlockBytes + 4096);
    readonly List<int> ids = [];
    FileStream? file;
    int segment = savedSegment;
    long length = savedLength;
    byte[] compressed = new byte[TagArchive.BlockBytes * 2];

    /// <summary>The segment written to, and how long it is, for the replay to save.</summary>
    public int Segment => segment;

    public long Length => file?.Length ?? length;

    public void Add(int meta, SubmittedTags tags, uint created)
    {
        TagArchive.Encode(block, tags, created);
        ids.Add(meta);
        if (block.WrittenCount >= TagArchive.BlockBytes || ids.Count == ushort.MaxValue) Flush();
    }

    /// <summary>Writes the block begun, and makes it durable with the segment.</summary>
    public void Flush()
    {
        if (ids.Count == 0)
        {
            file?.Flush(flushToDisk: true);
            return;
        }
        if (file is null && segment > 0 && length < TagArchive.SegmentLimit && File.Exists(TagArchive.SegmentPath(folder, segment)))
        {
            file = new FileStream(TagArchive.SegmentPath(folder, segment), FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);
            file.SetLength(length);
            file.Position = length;
        }
        if (file is null || file.Length >= TagArchive.SegmentLimit)
        {
            file?.Dispose();
            Directory.CreateDirectory(folder);
            segment = Math.Max(segment, TagArchive.Segments(folder).DefaultIfEmpty(0).Max()) + 1;
            file = new FileStream(TagArchive.SegmentPath(folder, segment), FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);
        }
        var raw = block.WrittenSpan;
        if (compressed.Length < BrotliEncoder.GetMaxCompressedLength(raw.Length) + 8) compressed = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length) + 8];
        if (!BrotliEncoder.TryCompress(raw, compressed.AsSpan(8), out int size, quality: 5, window: 22))
            throw new InvalidDataException("A block of submitted tags couldn't be compressed.");
        BinaryPrimitives.WriteInt32LittleEndian(compressed, raw.Length | TagArchive.WithCreated);
        BinaryPrimitives.WriteInt32LittleEndian(compressed.AsSpan(4), size);
        long offset = file.Position;
        file.Write(compressed, 0, size + 8);
        for (int i = 0; i < ids.Count; i++) written(ids[i], TagArchive.Location(segment, offset, i));
        ids.Clear();
        block.ResetWrittenCount();
        file.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        Flush();
        file?.Dispose();
    }
}

/// <summary>Reads rows of the tag archive by their location, a block at a time.</summary>
public sealed class TagArchiveReader(string folder) : IDisposable
{
    readonly Dictionary<int, SafeFileHandle> files = [];
    readonly Lock gate = new();

    public SubmittedTags? Read(ulong location) => ReadRow(location)?.Tags;

    /// <summary>A row with its creation time (0 when its block has none).</summary>
    public (SubmittedTags Tags, uint Created)? ReadRow(ulong location)
    {
        if (location == 0) return null;
        var (segment, offset, index) = TagArchive.Split(location);
        SafeFileHandle? handle;
        lock (gate)
            if (!files.TryGetValue(segment, out handle))
            {
                var path = TagArchive.SegmentPath(folder, segment);
                if (!File.Exists(path)) return null;
                files[segment] = handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
        Span<byte> header = stackalloc byte[8];
        if (RandomAccess.Read(handle, header, offset) != 8) throw new InvalidDataException("The submitted tags' archive is cut short.");
        int rawLength = BinaryPrimitives.ReadInt32LittleEndian(header), size = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        bool withCreated = (rawLength & TagArchive.WithCreated) != 0;
        rawLength &= ~TagArchive.WithCreated;
        if (rawLength is < 0 or > 1 << 24 || size is < 0 or > 1 << 24) throw new InvalidDataException("A block of submitted tags is damaged.");
        var compressed = ArrayPool<byte>.Shared.Rent(size);
        var raw = ArrayPool<byte>.Shared.Rent(rawLength);
        try
        {
            if (RandomAccess.Read(handle, compressed.AsSpan(0, size), offset + 8) != size) throw new InvalidDataException("The submitted tags' archive is cut short.");
            if (!BrotliDecoder.TryDecompress(compressed.AsSpan(0, size), raw.AsSpan(0, rawLength), out int written) || written != rawLength)
                throw new InvalidDataException("A block of submitted tags is damaged.");
            var tags = TagArchive.Decode(raw.AsSpan(0, rawLength), index, withCreated, out var created);
            return (tags, created);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var handle in files.Values) handle.Dispose();
            files.Clear();
        }
    }
}
