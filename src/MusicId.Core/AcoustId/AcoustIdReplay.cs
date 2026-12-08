using System.Globalization;
using System.Text.Json;

namespace Strongthium.MusicId.AcoustId;

/// <summary>How far the replay has got, saved after each batch of days in <c>state/progress.json</c>.
/// <see cref="TagsFrom"/> is the first day replayed with its submitted tags (an older music-id left them out), and
/// <see cref="TagsCaughtUp"/> how far the days before it have had theirs read since; <see cref="TagSegment"/> and
/// <see cref="TagLength"/> are where the tag archive ended at the save.</summary>
public sealed record ReplayProgress(int Format, string Codec, DateOnly? Through, long Links,
    DateOnly? TagsFrom = null, DateOnly? TagsCaughtUp = null, int TagSegment = 0, long TagLength = 0, long TagRows = 0)
{
    public const int CurrentFormat = 1;

    /// <summary>Whether every day replayed has had its tags read.</summary>
    public bool TagsComplete => Through is null || TagsFrom == DailyFiles.FirstDay || (TagsFrom is { } from && TagsCaughtUp >= from.AddDays(-1));
}

/// <summary>What the replay is doing, for the status.</summary>
public sealed record ReplayStep(DateOnly Day, double Fraction, string Message);

/// <summary>
/// Rolls AcoustID's daily files into music-id's own tables, day by day, keeping the newest row of every key:
/// <list type="bullet">
/// <item><c>state/tracks.bin</c>, <c>fingerprints.bin</c> and <c>links.bin</c>: every track, fingerprint and link,
/// with their merges, submission counts, creation times and disabled flags, indexed by AcoustID's ids;</item>
/// <item><c>archive/</c>: every fingerprint's values, encoded and checked (<see cref="Archive"/>);</item>
/// <item><c>tags/</c>, <c>state/meta-locations.bin</c> and <c>track-tags.bin</c>: the tags sent with fingerprints
/// (<see cref="TagArchive"/>), where each is, and each AcoustID's most submitted tags (<see cref="TrackTags"/>);</item>
/// <item><c>state/track-meta.bin</c>: every <c>track_meta</c> row, as it came (<see cref="TrackMetaRecord"/>);</item>
/// <item><c>state/track-updated.bin</c>, <c>fingerprint-updated.bin</c>: the <c>updated</c> time of <c>track</c> and
/// <c>track_fingerprint</c> rows, by id, for the few that have one;</item>
/// <item><c>state/changes/</c>: the ids each batch of days touched (<see cref="AcoustIdChanges"/>), so the index can be brought
/// up to date from them.</item>
/// </list>
/// Nothing is lost but older versions of a row, the JSON text and parts of a second. Progress is saved after each
/// batch of days, and a stopped replay continues from the last batch saved: applying a day twice gives the same
/// tables, since every row is the whole row.
/// </summary>
public sealed class AcoustIdReplay : IDisposable
{
    const long BatchBytes = 4L << 30;
    const int RowsPerBlock = 256;

    readonly string folder, stateFolder, archiveFolder;
    readonly FingerprintCodec codec;
    readonly RecordFile<TrackState> tracks;
    readonly RecordFile<FingerprintState> fingerprints;
    readonly RecordFile<LinkState> links;
    readonly RecordFile<TrackTags> trackTags;
    readonly RecordFile<ulong> metaLocations;
    readonly TagArchiveWriter tagWriter;
    readonly FileStream tagRows;
    readonly RecordFile<uint> trackUpdated, fingerprintUpdated;
    readonly string tagFolder;
    DateOnly? tagsFrom, tagsCaughtUp;
    /// <summary>Each link's place in links.bin, by its key: made when a day is first replayed, since only that needs
    /// it, and a patch or roll-in that only reads the tables doesn't spend the time and memory.</summary>
    Dictionary<(int Track, ulong Hi, ulong Lo), int>? linkIndex;
    readonly object[] stripes = Enumerable.Range(0, 1024).Select(_ => new object()).ToArray();
    readonly ArchiveWriter[] writers;
    int nextSegment;
    int Readers => Math.Clamp(writers.Length / 4, 1, 4);
    long linkCount;
    readonly System.Collections.Concurrent.ConcurrentBag<Block> spare = [];
    DateOnly? through;

    public AcoustIdReplay(string folder, FingerprintCodec? codec = null, int threads = 0)
    {
        this.folder = folder;
        this.codec = codec ?? FingerprintCodec.Default;
        stateFolder = Path.Combine(folder, "state");
        archiveFolder = Path.Combine(folder, "archive");
        Directory.CreateDirectory(stateFolder);
        Directory.CreateDirectory(archiveFolder);

        var saved = ReadProgress(folder);
        if (saved is not null && (saved.Format != ReplayProgress.CurrentFormat || saved.Codec != this.codec.Id))
            throw new InvalidDataException("The AcoustID tables were written by a different version of music-id. Delete the acoustid folder to replay from the start.");
        through = saved?.Through;
        linkCount = saved?.Links ?? 0;
        tagsFrom = saved?.TagsFrom;
        tagsCaughtUp = saved?.TagsCaughtUp;

        tracks = new RecordFile<TrackState>(Path.Combine(stateFolder, "tracks.bin"));
        fingerprints = new RecordFile<FingerprintState>(Path.Combine(stateFolder, "fingerprints.bin"));
        links = new RecordFile<LinkState>(Path.Combine(stateFolder, "links.bin"));
        trackTags = new RecordFile<TrackTags>(Path.Combine(stateFolder, "track-tags.bin"));
        metaLocations = new RecordFile<ulong>(Path.Combine(stateFolder, "meta-locations.bin"));
        tagFolder = Path.Combine(folder, "tags");
        trackUpdated = new RecordFile<uint>(Path.Combine(stateFolder, "track-updated.bin"));
        fingerprintUpdated = new RecordFile<uint>(Path.Combine(stateFolder, "fingerprint-updated.bin"));
        // Rows written after the last save are dropped: the days they came from are replayed again.
        tagRows = new FileStream(Path.Combine(stateFolder, "track-meta.bin"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        long keep = (saved?.TagRows ?? 0) * System.Runtime.CompilerServices.Unsafe.SizeOf<TrackMetaRecord>();
        if (tagRows.Length < keep) throw new InvalidDataException("The AcoustID tables' track_meta rows are cut short.");
        tagRows.SetLength(keep);
        tagRows.Position = keep;
        tagWriter = new TagArchiveWriter(tagFolder, saved?.TagSegment ?? 0, saved?.TagLength ?? 0, (meta, location) =>
        {
            metaLocations.EnsureCapacity(meta);
            metaLocations[meta] = location;
        });

        // Segments are never reopened: one left by a stopped replay may end in a part written after the last save.
        nextSegment = Archive.Segments(archiveFolder).DefaultIfEmpty(0).Max();
        writers = new ArchiveWriter[threads > 0 ? threads : Environment.ProcessorCount];
        for (int i = 0; i < writers.Length; i++) writers[i] = new ArchiveWriter(archiveFolder, () => Interlocked.Increment(ref nextSegment));
    }

    /// <summary>The last day replayed and saved, or null.</summary>
    public DateOnly? Through => through;

    public static string ProgressPath(string folder) => Path.Combine(folder, "state", "progress.json");

    public static ReplayProgress? ReadProgress(string folder)
    {
        var path = ProgressPath(folder);
        return File.Exists(path) ? JsonSerializer.Deserialize<ReplayProgress>(File.ReadAllText(path), Json.Options) : null;
    }

    /// <summary>Replays the downloaded days after the last one saved. Returns how many it replayed. <paramref name="until"/>, when given, is the last day to replay.</summary>
    public int Run(string downloads, IProgress<ReplayStep>? progress = null, CancellationToken cancel = default, DateOnly? until = null)
    {
        var days = DailyFiles.Find(downloads, through, until);
        if (days.Count == 0) return 0;
        long total = days.Sum(day => new FileInfo(day.File("fingerprint")).Length), done = 0;
        tagsFrom ??= days[0].Day;

        int start = 0;
        while (start < days.Count)
        {
            int end = start;
            long bytes = 0;
            // At least as many days as there are readers, so one big day doesn't leave the others idle.
            while (end < days.Count && (end - start < Readers || bytes < BatchBytes))
                bytes += new FileInfo(days[end++].File("fingerprint")).Length;
            var batch = days.GetRange(start, end - start);
            var touched = RunBatch(batch, cancel, fileBytes =>
            {
                var sum = Interlocked.Add(ref done, fileBytes);
                progress?.Report(new ReplayStep(batch[^1].Day, (double)sum / total,
                    string.Create(CultureInfo.InvariantCulture, $"Replaying AcoustID's days: {batch[0].Day:yyyy-MM-dd} to {batch[^1].Day:yyyy-MM-dd} ({100.0 * sum / total:0.0}% of {total / 1e9:0.#} GB)")));
            });
            AcoustIdChanges.Write(folder, batch[0].Day, batch[^1].Day, touched.Tracks, touched.Fingerprints, touched.Links);
            Save(batch[^1].Day);
            start = end;
        }
        return days.Count;
    }

    // Readers and encoders run on threads of their own, handing blocks over a bounded queue: on the thread pool, readers
    // waiting for room would hold threads the encoders need.
    (List<int> Tracks, List<int> Fingerprints, List<int> Links) RunBatch(List<AcoustIdDay> batch, CancellationToken outer, Action<long> fileDone)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var cancel = stop.Token;
        using var blocks = new System.Collections.Concurrent.BlockingCollection<Block>(writers.Length * 4);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Thread Start(string name, Action work)
        {
            var thread = new Thread(() =>
            {
                try { work(); }
                catch (Exception exception)
                {
                    if (exception is not OperationCanceledException) failures.Enqueue(exception);
                    stop.Cancel();
                }
            }) { Name = name, IsBackground = true };
            thread.Start();
            return thread;
        }

        List<int> tracksTouched = [], fingerprintsTouched = [], linksTouched = [];
        var small = Start("AcoustID small tables", () =>
        {
            foreach (var day in batch) ApplySmallTables(day, tracksTouched, fingerprintsTouched, linksTouched, cancel);
        });

        var stored = new List<int>[writers.Length];

        var workers = writers.Select((writer, i) => Start($"AcoustID encoder {i + 1}", () =>
        {
            var check = new uint[4096];
            var ids = stored[i] = [];
            foreach (var block in blocks.GetConsumingEnumerable(cancel))
            {
                Store(block, writer, ref check, ids);
                spare.Add(block);
            }
        })).ToArray();

        int next = -1, readersLeft = Readers;
        var readers = Enumerable.Range(0, Readers).Select(i => Start($"AcoustID reader {i + 1}", () =>
        {
            try
            {
                for (int d; (d = Interlocked.Increment(ref next)) < batch.Count;)
                {
                    ReadFingerprints(batch[d], blocks, cancel);
                    fileDone(new FileInfo(batch[d].File("fingerprint")).Length);
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref readersLeft) == 0) blocks.CompleteAdding();
            }
        })).ToArray();

        foreach (var thread in readers.Concat(workers).Append(small)) thread.Join();
        outer.ThrowIfCancellationRequested();
        if (failures.TryDequeue(out var failure)) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        foreach (var ids in stored) fingerprintsTouched.AddRange(ids);
        return (tracksTouched, fingerprintsTouched, linksTouched);
    }

    Block Take(int day)
    {
        if (!spare.TryTake(out var block)) block = new Block();
        block.Day = day;
        block.Rows.Clear();
        block.Used = 0;
        return block;
    }

    sealed class Block
    {
        public int Day;
        public readonly List<FingerprintRow> Rows = new(RowsPerBlock);
        public uint[] Values = new uint[RowsPerBlock * 1024];
        public int Used;
    }

    static int DayNumber(DateOnly day) => day.DayNumber - DailyFiles.FirstDay.DayNumber + 1;

    void ReadFingerprints(AcoustIdDay day, System.Collections.Concurrent.BlockingCollection<Block> output, CancellationToken cancel)
    {
        int number = DayNumber(day.Day);
        var block = Take(number);
        var values = new uint[2048];
        DailyFiles.ReadLines(day.File("fingerprint"), line =>
        {
            var row = FingerprintRow.Parse(line.Span, ref values);
            if (row.Id <= 0) throw new InvalidDataException($"A fingerprint row of {day.Day:yyyy-MM-dd} has no id.");
            if (block.Used + row.Count > block.Values.Length) Array.Resize(ref block.Values, Math.Max(block.Values.Length * 2, block.Used + row.Count));
            values.AsSpan(0, row.Count).CopyTo(block.Values.AsSpan(block.Used));
            block.Rows.Add(row);
            block.Used += row.Count;
            if (block.Rows.Count == RowsPerBlock)
            {
                output.Add(block, cancel);
                block = Take(number);
            }
        }, cancel);
        if (block.Rows.Count > 0) output.Add(block, cancel);
    }

    void Store(Block block, ArchiveWriter writer, ref uint[] check, List<int> stored)
    {
        int at = 0;
        foreach (var row in block.Rows)
        {
            var values = block.Values.AsSpan(at, row.Count);
            at += row.Count;
            if (check.Length < row.Count) check = new uint[row.Count];
            var location = writer.Add(codec, values, check);
            fingerprints.EnsureCapacity(row.Id);
            using (fingerprints.Use())
            lock (stripes[row.Id & (stripes.Length - 1)])
            {
                ref var state = ref fingerprints[row.Id];
                if (block.Day < state.Day) continue;
                state.Day = block.Day;
                state.Location = location;
                state.Count = row.Count;
                state.Length = (ushort)Math.Clamp(row.Length, 0, ushort.MaxValue);
                state.Created = row.Created;
                stored.Add(row.Id);
            }
        }
    }

    /// <summary>
    /// Reads the tags of the days replayed before tags were kept (<see cref="ReplayProgress.TagsFrom"/>), from the
    /// first day on. Which tags are an AcoustID's best doesn't depend on the order rows come in, so these older days
    /// can come after newer ones. What changes isn't saved as changes: the index takes all its tags again afterwards
    /// (<see cref="IndexTables.AddTags"/>). Returns how many days it read; progress is saved every 100 days.
    /// </summary>
    public int CatchUpTags(string downloads, IProgress<ReplayStep>? progress = null, CancellationToken cancel = default)
    {
        if (through is not DateOnly last) return 0;
        // Tags kept by none of the days replayed: all of them are to read.
        tagsFrom ??= last.AddDays(1);
        var from = tagsFrom.Value;
        if (from <= DailyFiles.FirstDay || tagsCaughtUp >= from.AddDays(-1)) return 0;
        var days = DailyFiles.Find(downloads, tagsCaughtUp ?? DailyFiles.FirstDay.AddDays(-1), from.AddDays(-1));
        long total = days.Sum(day => TagBytes(day)), done = 0;
        // Days are read and parsed several at a time, ahead, and applied in order.
        var parsed = new Queue<Task<(List<MetaRow>, List<TrackMetaRow>, List<(bool, int, uint)>)>>();
        int next = 0;
        for (int i = 0; i < days.Count; i++)
        {
            while (next < days.Count && parsed.Count < Math.Max(2, Environment.ProcessorCount / 2))
            {
                var day = days[next++];
                parsed.Enqueue(Task.Run(() => ParseCatchUp(day, cancel), cancel));
            }
            var (metas, rows, updated) = parsed.Dequeue().GetAwaiter().GetResult();
            ApplyTags(metas, rows, null);
            // Not in order here: the latest time wins.
            foreach (var (fingerprint, id, time) in updated)
            {
                var table = fingerprint ? fingerprintUpdated : trackUpdated;
                table.EnsureCapacity(id);
                if (time > table[id]) table[id] = time;
            }
            done += TagBytes(days[i]);
            progress?.Report(new ReplayStep(days[i].Day, total == 0 ? 1 : (double)done / total,
                string.Create(CultureInfo.InvariantCulture, $"Reading the tags of the days replayed before: {days[i].Day:yyyy-MM-dd} ({100.0 * done / Math.Max(1, total):0.0}% of {total / 1e9:0.#} GB)")));
            if (i % 100 == 99 || i == days.Count - 1)
            {
                tagsCaughtUp = days[i].Day;
                Save(last);
            }
        }
        return days.Count;
    }

    static long TagBytes(AcoustIdDay day) =>
        new[] { "meta", "track_meta", "track", "track_fingerprint" }.Sum(table => File.Exists(day.File(table)) ? new FileInfo(day.File(table)).Length : 0);

    /// <summary>For the catch-up: a day's tags, and the <c>updated</c> times of its track and track_fingerprint rows
    /// (true for a fingerprint's).</summary>
    static (List<MetaRow>, List<TrackMetaRow>, List<(bool, int, uint)>) ParseCatchUp(AcoustIdDay day, CancellationToken cancel)
    {
        var (metas, rows) = ParseTags(day, cancel);
        List<(bool, int, uint)> updated = [];
        DailyFiles.ReadLines(day.File("track"), line =>
        {
            var row = TrackRow.Parse(line.Span);
            if (row.Updated != 0 && row.Id > 0) updated.Add((false, row.Id, row.Updated));
        }, cancel);
        DailyFiles.ReadLines(day.File("track_fingerprint"), line =>
        {
            var row = TrackFingerprintRow.Parse(line.Span);
            if (row.Updated != 0 && row.FingerprintId > 0) updated.Add((true, row.FingerprintId, row.Updated));
        }, cancel);
        return (metas, rows, updated);
    }

    /// <summary>Whether every day replayed has had its tags read.</summary>
    public bool TagsComplete => new ReplayProgress(1, "", through, 0, tagsFrom, tagsCaughtUp).TagsComplete;

    /// <summary>A day's <c>meta</c> and <c>track_meta</c> rows; none for a day without them.</summary>
    static (List<MetaRow> Metas, List<TrackMetaRow> Rows) ParseTags(AcoustIdDay day, CancellationToken cancel)
    {
        List<MetaRow> metas = [];
        List<TrackMetaRow> rows = [];
        if (File.Exists(day.File("meta")))
            DailyFiles.ReadLines(day.File("meta"), line => metas.Add(MetaRow.Parse(line.Span)), cancel);
        if (File.Exists(day.File("track_meta")))
            DailyFiles.ReadLines(day.File("track_meta"), line => rows.Add(TrackMetaRow.Parse(line.Span)), cancel);
        return (metas, rows);
    }

    /// <summary>A day's tags: each <c>meta</c> row into the archive, then each <c>track_meta</c> row into the rows kept and
    /// its AcoustID's best, which <paramref name="touched"/> gets when it changes.</summary>
    void ApplyTags(List<MetaRow> metas, List<TrackMetaRow> rows, List<int>? touched)
    {
        foreach (var row in metas)
            if (row.Id > 0) tagWriter.Add(row.Id, row.Tags, row.Created);
        foreach (var row in rows)
        {
            if (row.TrackId <= 0 || row.MetaId <= 0) continue;
            var record = new TrackMetaRecord { Track = row.TrackId, Meta = row.MetaId, Count = row.SubmissionCount, Created = row.Created, Updated = row.Updated };
            tagRows.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<TrackMetaRecord>(ref record)));
            trackTags.EnsureCapacity(row.TrackId);
            ref var best = ref trackTags[row.TrackId];
            if (!best.BeatenBy(row.MetaId, row.SubmissionCount)) continue;
            best = new TrackTags { Meta = row.MetaId, Count = row.SubmissionCount };
            touched?.Add(row.TrackId);
        }
    }

    /// <summary>A row's <c>updated</c> time, or none: only written when there's one, or one to clear.</summary>
    static void SetUpdated(RecordFile<uint> table, int id, uint updated)
    {
        if (updated == 0 && id >= table.Capacity) return;
        table.EnsureCapacity(id);
        table[id] = updated;
    }

    void ApplySmallTables(AcoustIdDay day, List<int> tracksTouched, List<int> fingerprintsTouched, List<int> linksTouched, CancellationToken cancel)
    {
        var (metas, rows) = ParseTags(day, cancel);
        ApplyTags(metas, rows, tracksTouched);
        DailyFiles.ReadLines(day.File("track"), line =>
        {
            var row = TrackRow.Parse(line.Span);
            if (row.Id <= 0) throw new InvalidDataException($"A track row of {day.Day:yyyy-MM-dd} has no id.");
            tracks.EnsureCapacity(row.Id);
            tracks[row.Id] = new TrackState { Gid = row.Gid.ToGid(), NewId = row.NewId, Created = row.Created };
            SetUpdated(trackUpdated, row.Id, row.Updated);
            tracksTouched.Add(row.Id);
        }, cancel);

        DailyFiles.ReadLines(day.File("track_fingerprint"), line =>
        {
            var row = TrackFingerprintRow.Parse(line.Span);
            if (row.FingerprintId <= 0) throw new InvalidDataException($"A track_fingerprint row of {day.Day:yyyy-MM-dd} has no fingerprint.");
            fingerprints.EnsureCapacity(row.FingerprintId);
            using (fingerprints.Use())
            {
                ref var state = ref fingerprints[row.FingerprintId];
                state.Track = row.TrackId;
                state.SubmissionCount = row.SubmissionCount;
                state.Attached = row.Created;
            }
            SetUpdated(fingerprintUpdated, row.FingerprintId, row.Updated);
            fingerprintsTouched.Add(row.FingerprintId);
        }, cancel);

        if (linkIndex is null)
        {
            var built = new Dictionary<(int Track, ulong Hi, ulong Lo), int>((int)Math.Min(linkCount + (linkCount >> 4) + 1024, int.MaxValue));
            for (int i = 0; i < linkCount; i++)
            {
                ref var link = ref links[i];
                built[(link.Track, link.Mbid.Hi, link.Mbid.Lo)] = i;
            }
            linkIndex = built;
        }
        var keys = linkIndex;
        DailyFiles.ReadLines(day.File("track_mbid"), line =>
        {
            var row = TrackMbidRow.Parse(line.Span);
            var mbid = row.Mbid.ToGid();
            if (!keys.TryGetValue((row.TrackId, mbid.Hi, mbid.Lo), out var index))
            {
                index = (int)linkCount++;
                links.EnsureCapacity(index);
                keys[(row.TrackId, mbid.Hi, mbid.Lo)] = index;
            }
            links[index] = new LinkState
            {
                Track = row.TrackId, Mbid = mbid, SubmissionCount = row.SubmissionCount,
                Created = row.Created, Updated = row.Updated, Disabled = row.Disabled ? 1 : 0,
            };
            linksTouched.Add(index);
        }, cancel);
    }

    void Save(DateOnly day)
    {
        foreach (var writer in writers) writer.Flush();
        tagWriter.Flush();
        tracks.Flush();
        fingerprints.Flush();
        links.Flush();
        trackTags.Flush();
        metaLocations.Flush();
        tagRows.Flush(flushToDisk: true);
        trackUpdated.Flush();
        fingerprintUpdated.Flush();
        through = day;
        var path = ProgressPath(folder);
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(new ReplayProgress(ReplayProgress.CurrentFormat, codec.Id, day, linkCount,
            tagsFrom, tagsCaughtUp, tagWriter.Segment, tagWriter.Length, tagRows.Length / System.Runtime.CompilerServices.Unsafe.SizeOf<TrackMetaRecord>()), Json.Options));
        File.Move(path + ".new", path, overwrite: true);
    }

    // The tables, for building the index once the replay is saved.
    internal RecordFile<TrackState> Tracks => tracks;
    internal RecordFile<FingerprintState> Fingerprints => fingerprints;
    internal RecordFile<LinkState> Links => links;
    internal long LinkCount => linkCount;
    internal RecordFile<TrackTags> TrackTagTable => trackTags;
    internal RecordFile<ulong> MetaLocations => metaLocations;
    internal string TagFolder => tagFolder;
    internal string TagRowsPath => tagRows.Name;
    internal RecordFile<uint> TrackUpdated => trackUpdated;
    internal RecordFile<uint> FingerprintUpdated => fingerprintUpdated;
    internal string ArchiveFolder => archiveFolder;
    internal FingerprintCodec Codec => codec;

    public void Dispose()
    {
        foreach (var writer in writers) writer.Dispose();
        tagWriter.Dispose();
        tagRows.Dispose();
        trackUpdated.Dispose();
        fingerprintUpdated.Dispose();
        tracks.Dispose();
        fingerprints.Dispose();
        links.Dispose();
        trackTags.Dispose();
        metaLocations.Dispose();
    }

    internal static class Json
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            WriteIndented = true,
        };
    }
}
