using System.Buffers;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Every fingerprint AcoustID has published, encoded with <see cref="FingerprintCodec"/>, in segment files that are
/// only ever appended to (<c>archive/fp-00001.dat</c> …). A fingerprint is found by its location: segment, offset
/// and size in one number. The index points into it, so nothing is copied when a track gains or loses its links.
/// </summary>
public static class Archive
{
    /// <summary>A segment is closed and a new one started past this size.</summary>
    public const long SegmentLimit = 4L << 30;

    /// <summary>The most bytes one fingerprint can take (about 600,000 values).</summary>
    public const int MaxSize = 1 << 20;

    /// <summary>The most segments (each up to 4 GB).</summary>
    public const int MaxSegments = (1 << 12) - 1;

    public static ulong Location(int segment, long offset, int size) =>
        ((ulong)segment << 52) | ((ulong)offset << 20) | (uint)size;

    public static (int Segment, long Offset, int Size) Split(ulong location) =>
        ((int)(location >> 52), (long)((location >> 20) & 0xFFFFFFFF), (int)(location & 0xFFFFF));

    public static string SegmentPath(string folder, int segment) =>
        Path.Combine(folder, "fp-" + segment.ToString("D5", CultureInfo.InvariantCulture) + ".dat");

    public static IEnumerable<int> Segments(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "fp-*.dat")
                .Select(file => int.TryParse(Path.GetFileNameWithoutExtension(file)[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .Where(n => n > 0).Order()
            : [];
}

/// <summary>Appends fingerprints to segments of its own. One per thread.</summary>
internal sealed class ArchiveWriter : IDisposable
{
    readonly string folder;
    readonly Func<int> nextSegment;
    readonly ArrayBufferWriter<byte> encoded = new(4096);
    FileStream? file;
    int segment;
    long length;

    public ArchiveWriter(string folder, Func<int> nextSegment)
    {
        this.folder = folder;
        this.nextSegment = nextSegment;
    }

    /// <summary>Encodes the values, checks they decode to the same values, and appends them. Returns their location.</summary>
    public ulong Add(FingerprintCodec codec, ReadOnlySpan<uint> values, Span<uint> check)
    {
        encoded.ResetWrittenCount();
        int size = codec.Encode(values, encoded);
        codec.Decode(encoded.WrittenSpan, check[..values.Length]);
        if (!check[..values.Length].SequenceEqual(values))
            throw new InvalidDataException("A fingerprint didn't decode to its own values. Nothing more is written.");
        if (size >= Archive.MaxSize) throw new InvalidDataException("A fingerprint is too long to keep.");
        if (file is null || length + size > Archive.SegmentLimit)
        {
            Close();
            segment = nextSegment();
            if (segment > Archive.MaxSegments) throw new InvalidDataException("The archive has run out of segment numbers.");
            file = new FileStream(Archive.SegmentPath(folder, segment), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20);
            length = 0;
        }
        var location = Archive.Location(segment, length, size);
        file.Write(encoded.WrittenSpan);
        length += size;
        return location;
    }

    /// <summary>Writes what's buffered to the disk.</summary>
    public void Flush() => file?.Flush(flushToDisk: true);

    void Close()
    {
        file?.Flush(flushToDisk: true);
        file?.Dispose();
        file = null;
    }

    public void Dispose() => Close();
}

/// <summary>
/// Reads many fingerprints in the order they're kept, in large pieces: on a hard disk, reading each one by itself
/// costs a seek. The files are shared; each thread reads through a <see cref="Window"/> of its own.
/// </summary>
internal sealed class ArchiveFiles : IDisposable
{
    readonly Dictionary<int, (SafeFileHandle Handle, long Length)> segments = [];
    readonly FingerprintCodec codec;

    public ArchiveFiles(string folder, FingerprintCodec codec)
    {
        this.codec = codec;
        try
        {
            foreach (var segment in Archive.Segments(folder))
            {
                var handle = File.OpenHandle(Archive.SegmentPath(folder, segment), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                segments[segment] = (handle, RandomAccess.GetLength(handle));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>A reader for one thread, reading <paramref name="bytes"/> at a time.</summary>
    public Window NewWindow(int bytes = 16 << 20) => new(this, Math.Max(bytes, Archive.MaxSize));

    public void Dispose()
    {
        foreach (var s in segments.Values) s.Handle.Dispose();
        segments.Clear();
    }

    /// <summary>Holds a piece of one segment, and reads the next piece when a fingerprint is outside it. Fastest when
    /// asked in archive order.</summary>
    public sealed class Window(ArchiveFiles files, int bytes)
    {
        readonly byte[] buffer = new byte[bytes];
        int segment = -1;
        long start;
        int filled;

        /// <summary>Decodes the fingerprint at <paramref name="location"/> into <paramref name="values"/>.</summary>
        public void Read(ulong location, Span<uint> values)
        {
            var (at, offset, size) = Archive.Split(location);
            if (at != segment || offset < start || offset + size > start + filled) Fill(at, offset, size);
            files.codec.Decode(buffer.AsSpan((int)(offset - start), size), values);
        }

        void Fill(int at, long offset, int size)
        {
            if (!files.segments.TryGetValue(at, out var s) || offset + size > s.Length)
                throw new InvalidDataException("A fingerprint's place in the archive is missing.");
            int want = (int)Math.Min(buffer.Length, s.Length - offset), got = 0;
            while (got < want)
            {
                int n = RandomAccess.Read(s.Handle, buffer.AsSpan(got, want - got), offset + got);
                if (n == 0) break;
                got += n;
            }
            if (got < size) throw new InvalidDataException("A fingerprint's place in the archive is missing.");
            (segment, start, filled) = (at, offset, got);
        }
    }
}

/// <summary>Reads fingerprints from the archive, memory-mapped.</summary>
public sealed unsafe class ArchiveReader : IDisposable
{
    readonly Dictionary<int, (MemoryMappedFile Map, MemoryMappedViewAccessor View, long Length, nint Pointer)> segments = [];
    readonly FingerprintCodec codec;

    public ArchiveReader(string folder, FingerprintCodec codec)
    {
        this.codec = codec;
        foreach (var segment in Archive.Segments(folder))
        {
            var path = Archive.SegmentPath(folder, segment);
            var length = new FileInfo(path).Length;
            if (length == 0) continue;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* pointer = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            segments[segment] = (map, view, length, (nint)(pointer + view.PointerOffset));
        }
    }

    public long Bytes => segments.Values.Sum(s => s.Length);

    public ReadOnlySpan<byte> Encoded(ulong location)
    {
        var (segment, offset, size) = Archive.Split(location);
        if (!segments.TryGetValue(segment, out var s) || offset + size > s.Length)
            throw new InvalidDataException("A fingerprint's place in the archive is missing.");
        return new ReadOnlySpan<byte>((byte*)s.Pointer + offset, size);
    }

    /// <summary>Decodes the fingerprint at <paramref name="location"/> into <paramref name="values"/>.</summary>
    public void Read(ulong location, Span<uint> values) => codec.Decode(Encoded(location), values);

    public void Dispose()
    {
        foreach (var s in segments.Values)
        {
            s.View.SafeMemoryMappedViewHandle.ReleasePointer();
            s.View.Dispose();
            s.Map.Dispose();
        }
        segments.Clear();
    }
}
