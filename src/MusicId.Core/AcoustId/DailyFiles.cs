using System.Buffers.Text;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace Strongthium.MusicId.AcoustId;

/// <summary>Gets a fingerprint row with its values, good until the next.</summary>
public delegate void FingerprintVisitor(in FingerprintRow row, ReadOnlySpan<uint> values);

/// <summary>A day of AcoustID's rows, to replay: AcoustID's own files (<see cref="AcoustIdDay"/>) or music-id's condensed
/// one (<see cref="CondensedDay"/>). Each table's rows come in the order the day has them.</summary>
public interface IAcoustIdDay
{
    DateOnly Day { get; }

    /// <summary>How big the day's fingerprints are, to share out the work and say how far it's got.</summary>
    long FingerprintBytes { get; }

    void Tracks(Action<TrackRow> row, CancellationToken cancel);
    void Fingerprints(FingerprintVisitor row, CancellationToken cancel);
    void TrackFingerprints(Action<TrackFingerprintRow> row, CancellationToken cancel);
    void TrackMbids(Action<TrackMbidRow> row, CancellationToken cancel);
    void Metas(Action<MetaRow> row, CancellationToken cancel);
    void TrackMetas(Action<TrackMetaRow> row, CancellationToken cancel);
}

/// <summary>A day of AcoustID's update files, as music-id-fetch keeps them: <c>acoustid/yyyy/yyyy-MM/yyyy-MM-dd-table-update.jsonl.gz</c>.
/// <c>meta</c> and <c>track_meta</c> may be missing.</summary>
public sealed record AcoustIdDay(DateOnly Day, string Folder) : IAcoustIdDay
{
    public string File(string table) => Path.Combine(Folder, $"{Day:yyyy-MM-dd}-{table}-update.jsonl.gz");

    public long FingerprintBytes => new FileInfo(File("fingerprint")).Length;

    public void Tracks(Action<TrackRow> row, CancellationToken cancel) =>
        DailyFiles.ReadLines(File("track"), line => row(TrackRow.Parse(line.Span)), cancel);

    public void Fingerprints(FingerprintVisitor row, CancellationToken cancel)
    {
        var values = new uint[2048];
        DailyFiles.ReadLines(File("fingerprint"), line =>
        {
            var parsed = FingerprintRow.Parse(line.Span, ref values);
            row(parsed, values.AsSpan(0, parsed.Count));
        }, cancel);
    }

    public void TrackFingerprints(Action<TrackFingerprintRow> row, CancellationToken cancel) =>
        DailyFiles.ReadLines(File("track_fingerprint"), line => row(TrackFingerprintRow.Parse(line.Span)), cancel);

    public void TrackMbids(Action<TrackMbidRow> row, CancellationToken cancel) =>
        DailyFiles.ReadLines(File("track_mbid"), line => row(TrackMbidRow.Parse(line.Span)), cancel);

    public void Metas(Action<MetaRow> row, CancellationToken cancel)
    {
        if (System.IO.File.Exists(File("meta"))) DailyFiles.ReadLines(File("meta"), line => row(MetaRow.Parse(line.Span)), cancel);
    }

    public void TrackMetas(Action<TrackMetaRow> row, CancellationToken cancel)
    {
        if (System.IO.File.Exists(File("track_meta"))) DailyFiles.ReadLines(File("track_meta"), line => row(TrackMetaRow.Parse(line.Span)), cancel);
    }
}

/// <summary>Finds the days that have been downloaded, and reads their rows.</summary>
public static class DailyFiles
{
    /// <summary>The tables a day needs before it's replayed. <c>meta</c> and <c>track_meta</c> are optional.</summary>
    public static readonly string[] Tables = ["track", "fingerprint", "track_fingerprint", "track_mbid"];

    /// <summary>AcoustID's first day.</summary>
    public static readonly DateOnly FirstDay = new(2011, 8, 19);

    /// <summary>
    /// The downloaded days after <paramref name="after"/>, in order, stopping at the first day that isn't complete: a
    /// day can't be replayed before the ones before it. A file still being downloaded is a <c>.part</c> file, so a file
    /// that's there is whole.
    /// </summary>
    public static List<AcoustIdDay> Find(string downloads, DateOnly? after, DateOnly? until = null)
    {
        var days = new List<AcoustIdDay>();
        var root = Path.Combine(downloads, "acoustid");
        if (!Directory.Exists(root)) return days;
        var present = new Dictionary<DateOnly, string>();
        foreach (var yearFolder in Directory.EnumerateDirectories(root))
        foreach (var monthFolder in Directory.EnumerateDirectories(yearFolder))
        foreach (var file in Directory.EnumerateFiles(monthFolder, "*-track_mbid-update.jsonl.gz"))
            if (DateOnly.TryParseExact(Path.GetFileName(file)[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                present[day] = monthFolder;

        for (var day = after?.AddDays(1) ?? FirstDay; (until is null || day <= until) && present.TryGetValue(day, out var folder); day = day.AddDays(1))
        {
            var candidate = new AcoustIdDay(day, folder);
            if (!Tables.All(table => System.IO.File.Exists(candidate.File(table)))) break;
            days.Add(candidate);
        }
        return days;
    }

    /// <summary>Calls <paramref name="line"/> with each line of a gzipped JSON-lines file.</summary>
    public static void ReadLines(string path, Action<ReadOnlyMemory<byte>> line, CancellationToken cancel = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        var buffer = new byte[1 << 20];
        int start = 0, end = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                end -= start;
                start = 0;
            }
            if (end == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            int read = gzip.Read(buffer, end, buffer.Length - end);
            end += read;
            int newline;
            while ((newline = Array.IndexOf(buffer, (byte)'\n', start, end - start)) >= 0)
            {
                if (newline > start) line(buffer.AsMemory(start, newline - start));
                start = newline + 1;
            }
            if (read == 0)
            {
                if (end > start) line(buffer.AsMemory(start, end - start));
                return;
            }
        }
    }

    /// <summary>Seconds since 1970 (UTC) of a time like <c>2011-08-19T12:46:15.966851+00:00</c>; parts of a second
    /// are dropped.</summary>
    public static uint Seconds(ReadOnlySpan<byte> text)
    {
        if (text.Length < 19 || text[4] != '-' || text[10] != 'T') throw new InvalidDataException("A time isn't in the expected form.");
        var time = new DateTime(Number(text, 0, 4), Number(text, 5, 2), Number(text, 8, 2), Number(text, 11, 2), Number(text, 14, 2), Number(text, 17, 2), DateTimeKind.Utc);
        int at = 19;
        if (at < text.Length && text[at] == '.') { at++; while (at < text.Length && char.IsAsciiDigit((char)text[at])) at++; }
        if (at + 6 <= text.Length && (text[at] == '+' || text[at] == '-'))
        {
            var offset = TimeSpan.FromMinutes(Number(text, at + 1, 2) * 60 + Number(text, at + 4, 2));
            time = text[at] == '+' ? time - offset : time + offset;
        }
        return (uint)Math.Max(0, (time - DateTime.UnixEpoch).TotalSeconds);
    }

    static int Number(ReadOnlySpan<byte> text, int at, int digits)
    {
        int n = 0;
        for (int i = 0; i < digits; i++) n = n * 10 + (text[at + i] - (byte)'0');
        return n;
    }

    internal static Guid ReadGuid(ref Utf8JsonReader reader)
    {
        if (!Utf8Parser.TryParse(reader.ValueSpan, out Guid guid, out _, 'D')) throw new InvalidDataException("An id isn't a UUID.");
        return guid;
    }
}

/// <summary>A row of <c>track</c>: an AcoustID. <see cref="NewId"/> is set when it was merged into another.</summary>
public record struct TrackRow(int Id, Guid Gid, int NewId, uint Created, uint Updated = 0)
{
    public static TrackRow Parse(ReadOnlySpan<byte> line)
    {
        var row = new TrackRow();
        var reader = new Utf8JsonReader(line);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.ValueSpan;
            reader.Read();
            if (name.SequenceEqual("id"u8)) row.Id = reader.GetInt32();
            else if (name.SequenceEqual("gid"u8)) row.Gid = DailyFiles.ReadGuid(ref reader);
            else if (name.SequenceEqual("new_id"u8)) row.NewId = reader.TokenType == JsonTokenType.Null ? 0 : reader.GetInt32();
            else if (name.SequenceEqual("created"u8)) row.Created = DailyFiles.Seconds(reader.ValueSpan);
            else if (name.SequenceEqual("updated"u8)) row.Updated = reader.TokenType == JsonTokenType.Null ? 0 : DailyFiles.Seconds(reader.ValueSpan);
            else reader.Skip();
        }
        return row;
    }
}

/// <summary>A row of <c>track_fingerprint</c>: which track a fingerprint belongs to.</summary>
public record struct TrackFingerprintRow(int TrackId, int FingerprintId, int SubmissionCount, uint Created, uint Updated = 0)
{
    public static TrackFingerprintRow Parse(ReadOnlySpan<byte> line)
    {
        var row = new TrackFingerprintRow();
        var reader = new Utf8JsonReader(line);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.ValueSpan;
            reader.Read();
            if (name.SequenceEqual("track_id"u8)) row.TrackId = reader.GetInt32();
            else if (name.SequenceEqual("fingerprint_id"u8)) row.FingerprintId = reader.GetInt32();
            else if (name.SequenceEqual("submission_count"u8)) row.SubmissionCount = reader.GetInt32();
            else if (name.SequenceEqual("created"u8)) row.Created = DailyFiles.Seconds(reader.ValueSpan);
            else if (name.SequenceEqual("updated"u8)) row.Updated = reader.TokenType == JsonTokenType.Null ? 0 : DailyFiles.Seconds(reader.ValueSpan);
            else reader.Skip();
        }
        return row;
    }
}

/// <summary>A row of <c>track_mbid</c>: a link from a track to a MusicBrainz recording, keyed by both.</summary>
public record struct TrackMbidRow(int TrackId, Guid Mbid, int SubmissionCount, bool Disabled, uint Created, uint Updated)
{
    public static TrackMbidRow Parse(ReadOnlySpan<byte> line)
    {
        var row = new TrackMbidRow();
        var reader = new Utf8JsonReader(line);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.ValueSpan;
            reader.Read();
            if (name.SequenceEqual("track_id"u8)) row.TrackId = reader.GetInt32();
            else if (name.SequenceEqual("mbid"u8)) row.Mbid = DailyFiles.ReadGuid(ref reader);
            else if (name.SequenceEqual("submission_count"u8)) row.SubmissionCount = reader.GetInt32();
            else if (name.SequenceEqual("disabled"u8)) row.Disabled = reader.TokenType == JsonTokenType.True;
            else if (name.SequenceEqual("created"u8)) row.Created = DailyFiles.Seconds(reader.ValueSpan);
            else if (name.SequenceEqual("updated"u8)) row.Updated = reader.TokenType == JsonTokenType.Null ? 0 : DailyFiles.Seconds(reader.ValueSpan);
            else reader.Skip();
        }
        return row;
    }
}

/// <summary>A row of <c>fingerprint</c>. The values are read into a buffer the caller gives, and <see cref="Count"/>
/// says how many there are. <see cref="Length"/> is the song's length in seconds.</summary>
public record struct FingerprintRow(int Id, int Count, int Length, uint Created)
{
    public static FingerprintRow Parse(ReadOnlySpan<byte> line, ref uint[] values)
    {
        var row = new FingerprintRow();
        var reader = new Utf8JsonReader(line);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.ValueSpan;
            reader.Read();
            if (name.SequenceEqual("id"u8)) row.Id = reader.GetInt32();
            else if (name.SequenceEqual("fingerprint"u8))
            {
                int count = 0;
                while (reader.Read() && reader.TokenType == JsonTokenType.Number)
                {
                    if (count == values.Length) Array.Resize(ref values, values.Length * 2);
                    values[count++] = reader.TryGetInt32(out var signed) ? unchecked((uint)signed) : reader.GetUInt32();
                }
                row.Count = count;
            }
            else if (name.SequenceEqual("length"u8)) row.Length = reader.GetInt32();
            else if (name.SequenceEqual("created"u8)) row.Created = DailyFiles.Seconds(reader.ValueSpan);
            else reader.Skip();
        }
        return row;
    }
}

/// <summary>A row of <c>meta</c>: the tags sent with a fingerprint. AcoustID keeps each set of tags once, and
/// <c>track_meta</c> says which AcoustIDs it was sent for, and how often.</summary>
public record struct MetaRow(int Id, SubmittedTags Tags, uint Created)
{
    public static MetaRow Parse(ReadOnlySpan<byte> line)
    {
        int id = 0;
        long? track = null, disc = null, year = null;
        uint created = 0;
        string? title = null, artist = null, album = null, albumArtist = null;
        var reader = new Utf8JsonReader(line);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.ValueSpan;
            reader.Read();
            if (name.SequenceEqual("id"u8)) id = reader.GetInt32();
            else if (name.SequenceEqual("track"u8)) title = Text(ref reader);
            else if (name.SequenceEqual("artist"u8)) artist = Text(ref reader);
            else if (name.SequenceEqual("album"u8)) album = Text(ref reader);
            else if (name.SequenceEqual("album_artist"u8)) albumArtist = Text(ref reader);
            else if (name.SequenceEqual("track_no"u8)) track = Number(ref reader);
            else if (name.SequenceEqual("disc_no"u8)) disc = Number(ref reader);
            else if (name.SequenceEqual("year"u8)) year = Number(ref reader);
            else if (name.SequenceEqual("created"u8)) created = DailyFiles.Seconds(reader.ValueSpan);
            else reader.Skip();
        }
        return new MetaRow(id, new SubmittedTags(title, artist, album, albumArtist, track, disc, year), created);
    }

    // As sent: answers tidy them (Lookups.Submitted).
    static string? Text(ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.String ? reader.GetString() : null;

    static long? Number(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n) ? n : null;
}

/// <summary>A row of <c>track_meta</c>: how many submissions gave a set of tags for an AcoustID.</summary>
public record struct TrackMetaRow(int TrackId, int MetaId, int SubmissionCount, uint Created, uint Updated = 0)
{
    public static TrackMetaRow Parse(ReadOnlySpan<byte> line)
    {
        var row = new TrackMetaRow();
        var reader = new Utf8JsonReader(line);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.ValueSpan;
            reader.Read();
            if (name.SequenceEqual("track_id"u8)) row.TrackId = reader.GetInt32();
            else if (name.SequenceEqual("meta_id"u8)) row.MetaId = reader.GetInt32();
            else if (name.SequenceEqual("submission_count"u8)) row.SubmissionCount = reader.GetInt32();
            else if (name.SequenceEqual("updated"u8)) row.Updated = reader.TokenType == JsonTokenType.Null ? 0 : DailyFiles.Seconds(reader.ValueSpan);
            else if (name.SequenceEqual("created"u8)) row.Created = DailyFiles.Seconds(reader.ValueSpan);
            else reader.Skip();
        }
        return row;
    }
}
