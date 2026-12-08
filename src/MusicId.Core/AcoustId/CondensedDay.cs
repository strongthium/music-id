using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// A day of AcoustID's rows in music-id's own form: every row of the day's <c>track</c>, <c>fingerprint</c>,
/// <c>track_fingerprint</c>, <c>track_mbid</c>, <c>meta</c> and <c>track_meta</c> files, with every value they hold but
/// the JSON itself and parts of a second. Fingerprints are kept with <see cref="FingerprintCodec"/> (about 14.5 bits a
/// value); the other rows as varints, compressed with Brotli. One file a day, <c>acoustid-yyyy-MM-dd.day</c>:
/// <list type="bullet">
/// <item>a header: <c>MIDAY</c>, format 1, the codec's id, and the day;</item>
/// <item>seven sections, in this order: tracks, fingerprints (their rows, then their values, not compressed again),
/// track_fingerprint, track_mbid, meta, track_meta. Each starts with its row count, its length before and after
/// compressing, and whether it's compressed.</item>
/// </list>
/// Replaying the file gives the very tables replaying the day's own files gives.
/// </summary>
public sealed class CondensedDay : IAcoustIdDay
{
    public const int Format = 1;
    static readonly byte[] Magic = "MIDAY"u8.ToArray();
    const int HeaderBytes = 8 + 16 + 4, SectionBytes = 4 + 8 + 8 + 1, Sections = 7;
    enum Section { Tracks, FingerprintRows, FingerprintValues, TrackFingerprints, TrackMbids, Metas, TrackMetas }

    readonly string path;
    readonly FingerprintCodec codec;
    readonly (long Offset, int Rows, long Raw, long Stored, bool Compressed)[] sections = new (long, int, long, long, bool)[Sections];

    /// <summary>Opens a day's file, checking it's whole and made with <paramref name="codec"/>.</summary>
    public CondensedDay(string path, FingerprintCodec codec)
    {
        this.path = path;
        this.codec = codec;
        using var file = Open();
        Span<byte> header = stackalloc byte[HeaderBytes];
        file.ReadExactly(header);
        if (!header[..5].SequenceEqual(Magic) || header[5] != Format)
            throw new InvalidDataException($"{Path.GetFileName(path)} isn't a day of AcoustID's rows in music-id's form, or of another format.");
        if (Encoding.ASCII.GetString(header.Slice(8, 16)) != codec.Id)
            throw new InvalidDataException($"{Path.GetFileName(path)} was made with another fingerprint codec.");
        Day = DateOnly.FromDayNumber(BinaryPrimitives.ReadInt32LittleEndian(header[24..]));
        long at = HeaderBytes;
        Span<byte> section = stackalloc byte[SectionBytes];
        for (int s = 0; s < Sections; s++)
        {
            file.Position = at;
            file.ReadExactly(section);
            var stored = BinaryPrimitives.ReadInt64LittleEndian(section[12..]);
            sections[s] = (at + SectionBytes, BinaryPrimitives.ReadInt32LittleEndian(section), BinaryPrimitives.ReadInt64LittleEndian(section[4..]), stored, section[20] != 0);
            at += SectionBytes + stored;
        }
        if (at != file.Length) throw new InvalidDataException($"{Path.GetFileName(path)} is cut short, or has more than a day in it.");
    }

    public DateOnly Day { get; }

    public long FingerprintBytes => sections[(int)Section.FingerprintValues].Stored + sections[(int)Section.FingerprintRows].Stored;

    /// <summary>How many rows of each table: tracks, fingerprints, track_fingerprint, track_mbid, meta, track_meta.</summary>
    public IReadOnlyList<int> Rows => [sections[0].Rows, sections[1].Rows, sections[3].Rows, sections[4].Rows, sections[5].Rows, sections[6].Rows];

    public static string FileName(DateOnly day) => $"acoustid-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.day";

    FileStream Open() => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16);

    byte[] Read(Section which)
    {
        var (offset, _, raw, stored, compressed) = sections[(int)which];
        if (raw > Array.MaxLength) throw new InvalidDataException($"{Path.GetFileName(path)} has a section too big to read.");
        using var file = Open();
        file.Position = offset;
        var data = new byte[raw];
        if (!compressed) file.ReadExactly(data);
        else
        {
            using var brotli = new BrotliStream(new SubStream(file, stored), CompressionMode.Decompress);
            brotli.ReadExactly(data);
        }
        return data;
    }

    void Each(Section which, CancellationToken cancel, Action<Reader> row)
    {
        var reader = new Reader(Read(which));
        for (int i = 0; i < sections[(int)which].Rows; i++)
        {
            if ((i & 0xFFFF) == 0) cancel.ThrowIfCancellationRequested();
            row(reader);
        }
        if (!reader.AtEnd) throw new InvalidDataException($"{Path.GetFileName(path)} has more in a section than its rows.");
    }

    public void Tracks(Action<TrackRow> row, CancellationToken cancel) =>
        Each(Section.Tracks, cancel, r => row(new TrackRow(r.Int(), r.Guid(), r.Int(), r.Time(), r.Time())));

    public void Fingerprints(FingerprintVisitor row, CancellationToken cancel)
    {
        var rows = new Reader(Read(Section.FingerprintRows));
        var (offset, _, _, stored, _) = sections[(int)Section.FingerprintValues];
        using var file = Open();
        file.Position = offset;
        var encoded = new byte[4096];
        var values = new uint[4096];
        long used = 0;
        for (int i = 0; i < sections[(int)Section.FingerprintRows].Rows; i++)
        {
            if ((i & 0xFFF) == 0) cancel.ThrowIfCancellationRequested();
            var fingerprint = new FingerprintRow(rows.Int(), rows.Int(), rows.Int(), rows.Time());
            int size = rows.Int();
            if (size < 0 || used + size > stored) throw new InvalidDataException($"{Path.GetFileName(path)} has a fingerprint past its values.");
            if (encoded.Length < size) encoded = new byte[size];
            if (values.Length < fingerprint.Count) values = new uint[fingerprint.Count];
            file.ReadExactly(encoded, 0, size);
            used += size;
            codec.Decode(encoded.AsSpan(0, size), values.AsSpan(0, fingerprint.Count));
            row(fingerprint, values.AsSpan(0, fingerprint.Count));
        }
        if (!rows.AtEnd || used != stored) throw new InvalidDataException($"{Path.GetFileName(path)}'s fingerprints don't match their values.");
    }

    public void TrackFingerprints(Action<TrackFingerprintRow> row, CancellationToken cancel) =>
        Each(Section.TrackFingerprints, cancel, r => row(new TrackFingerprintRow(r.Int(), r.Int(), r.Int(), r.Time(), r.Time())));

    public void TrackMbids(Action<TrackMbidRow> row, CancellationToken cancel) =>
        Each(Section.TrackMbids, cancel, r => row(new TrackMbidRow(r.Int(), r.Guid(), r.Int(), r.Byte() != 0, r.Time(), r.Time())));

    public void Metas(Action<MetaRow> row, CancellationToken cancel) =>
        Each(Section.Metas, cancel, r =>
        {
            int id = r.Int();
            var tags = new SubmittedTags(r.Text(), r.Text(), r.Text(), r.Text(), r.Number(), r.Number(), r.Number());
            row(new MetaRow(id, tags, r.Time()));
        });

    public void TrackMetas(Action<TrackMetaRow> row, CancellationToken cancel) =>
        Each(Section.TrackMetas, cancel, r => row(new TrackMetaRow(r.Int(), r.Int(), r.Int(), r.Time(), r.Time())));

    /// <summary>
    /// Writes a day's rows (AcoustID's own files, usually) into <paramref name="path"/>, as <c>.part</c> first and renamed
    /// once whole. Each fingerprint is decoded again and checked before it's kept. Returns the bytes written.
    /// </summary>
    public static long Write(IAcoustIdDay day, string path, FingerprintCodec codec, CancellationToken cancel = default)
    {
        var tracks = new Writer();
        var fingerprintRows = new Writer();
        var values = new ArrayBufferWriter<byte>(1 << 20);
        var trackFingerprints = new Writer();
        var trackMbids = new Writer();
        var metas = new Writer();
        var trackMetas = new Writer();
        var check = new uint[4096];

        day.Tracks(row => tracks.Row().Int(row.Id).Guid(row.Gid).Int(row.NewId).Time(row.Created).Time(row.Updated), cancel);
        day.Fingerprints((in FingerprintRow row, ReadOnlySpan<uint> v) =>
        {
            int before = values.WrittenCount;
            int size = codec.Encode(v, values);
            if (check.Length < v.Length) check = new uint[v.Length];
            codec.Decode(values.WrittenSpan[before..], check.AsSpan(0, v.Length));
            if (!check.AsSpan(0, v.Length).SequenceEqual(v)) throw new InvalidDataException($"Fingerprint {row.Id} didn't decode to its values.");
            fingerprintRows.Row().Int(row.Id).Int(row.Count).Int(row.Length).Time(row.Created).Int(size);
        }, cancel);
        day.TrackFingerprints(row => trackFingerprints.Row().Int(row.TrackId).Int(row.FingerprintId).Int(row.SubmissionCount).Time(row.Created).Time(row.Updated), cancel);
        day.TrackMbids(row => trackMbids.Row().Int(row.TrackId).Guid(row.Mbid).Int(row.SubmissionCount).Byte(row.Disabled ? (byte)1 : (byte)0).Time(row.Created).Time(row.Updated), cancel);
        day.Metas(row => metas.Row().Int(row.Id).Text(row.Tags.Title).Text(row.Tags.Artist).Text(row.Tags.Album).Text(row.Tags.AlbumArtist)
            .Number(row.Tags.Track).Number(row.Tags.Disc).Number(row.Tags.Year).Time(row.Created), cancel);
        day.TrackMetas(row => trackMetas.Row().Int(row.TrackId).Int(row.MetaId).Int(row.SubmissionCount).Time(row.Created).Time(row.Updated), cancel);

        var part = path + ".part";
        using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            Span<byte> header = stackalloc byte[HeaderBytes];
            header.Clear();
            Magic.CopyTo(header);
            header[5] = Format;
            Encoding.ASCII.GetBytes(codec.Id, header.Slice(8, 16));
            BinaryPrimitives.WriteInt32LittleEndian(header[24..], day.Day.DayNumber);
            file.Write(header);
            WriteSection(file, tracks.Rows, tracks.Bytes, compress: true);
            WriteSection(file, fingerprintRows.Rows, fingerprintRows.Bytes, compress: true);
            WriteSection(file, fingerprintRows.Rows, values.WrittenSpan, compress: false);
            WriteSection(file, trackFingerprints.Rows, trackFingerprints.Bytes, compress: true);
            WriteSection(file, trackMbids.Rows, trackMbids.Bytes, compress: true);
            WriteSection(file, metas.Rows, metas.Bytes, compress: true);
            WriteSection(file, trackMetas.Rows, trackMetas.Bytes, compress: true);
            file.Flush(flushToDisk: true);
        }
        File.Move(part, path, overwrite: true);
        return new FileInfo(path).Length;
    }

    static void WriteSection(FileStream file, int rows, ReadOnlySpan<byte> raw, bool compress)
    {
        byte[]? packed = null;
        int stored = raw.Length;
        if (compress && raw.Length > 0)
        {
            packed = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
            if (!BrotliEncoder.TryCompress(raw, packed, out stored, quality: 9, window: 24))
                throw new InvalidDataException("A day's rows couldn't be compressed.");
        }
        Span<byte> header = stackalloc byte[SectionBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, rows);
        BinaryPrimitives.WriteInt64LittleEndian(header[4..], raw.Length);
        BinaryPrimitives.WriteInt64LittleEndian(header[12..], stored);
        header[20] = packed is null ? (byte)0 : (byte)1;
        file.Write(header);
        if (packed is null) file.Write(raw);
        else file.Write(packed, 0, stored);
    }

    /// <summary>Rows written one after another: whole numbers zigzagged into varints, times as varints, ids as 16 bytes,
    /// text as its length plus one (0 for none) and its UTF-8, numbers that may be missing zigzagged plus one.</summary>
    sealed class Writer
    {
        readonly ArrayBufferWriter<byte> bytes = new(1 << 16);

        public int Rows { get; private set; }

        public ReadOnlySpan<byte> Bytes => bytes.WrittenSpan;

        public Writer Row()
        {
            Rows++;
            return this;
        }

        public Writer Int(int value) => Varint((ulong)(uint)((value << 1) ^ (value >> 31)));

        public Writer Time(uint value) => Varint(value);

        public Writer Byte(byte value)
        {
            bytes.GetSpan(1)[0] = value;
            bytes.Advance(1);
            return this;
        }

        public Writer Guid(Guid value)
        {
            value.TryWriteBytes(bytes.GetSpan(16));
            bytes.Advance(16);
            return this;
        }

        public Writer Text(string? value)
        {
            if (value is null) return Varint(0);
            int length = Encoding.UTF8.GetByteCount(value);
            Varint((ulong)length + 1);
            bytes.Advance(Encoding.UTF8.GetBytes(value, bytes.GetSpan(length)));
            return this;
        }

        public Writer Number(long? value) => Varint(value is { } n ? ((ulong)(n << 1) ^ (ulong)(n >> 63)) + 1 : 0);

        Writer Varint(ulong value)
        {
            var span = bytes.GetSpan(10);
            int n = 0;
            for (; value >= 0x80; value >>= 7) span[n++] = (byte)(value | 0x80);
            span[n++] = (byte)value;
            bytes.Advance(n);
            return this;
        }
    }

    sealed class Reader(byte[] data)
    {
        int at;

        public bool AtEnd => at == data.Length;

        public int Int()
        {
            var z = (uint)Varint();
            return (int)(z >> 1) ^ -(int)(z & 1);
        }

        public uint Time() => (uint)Varint();

        public byte Byte() => at < data.Length ? data[at++] : throw Damaged();

        public Guid Guid()
        {
            if (at + 16 > data.Length) throw Damaged();
            var value = new Guid(data.AsSpan(at, 16));
            at += 16;
            return value;
        }

        public string? Text()
        {
            var length = Varint();
            if (length == 0) return null;
            if ((long)length - 1 > data.Length - at) throw Damaged();
            var value = Encoding.UTF8.GetString(data, at, (int)length - 1);
            at += (int)length - 1;
            return value;
        }

        public long? Number()
        {
            var value = Varint();
            return value == 0 ? null : (long)((value - 1) >> 1) ^ -(long)((value - 1) & 1);
        }

        ulong Varint()
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                if (at >= data.Length || shift > 63) throw Damaged();
                byte b = data[at++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return value;
            }
        }

        static InvalidDataException Damaged() => new("A day of AcoustID's rows in music-id's form is damaged.");
    }

    /// <summary>A stretch of a stream, from where it is, <c>length</c> bytes long.</summary>
    sealed class SubStream(Stream inner, long length) : Stream
    {
        long left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (left <= 0) return 0;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, left));
            left -= n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
