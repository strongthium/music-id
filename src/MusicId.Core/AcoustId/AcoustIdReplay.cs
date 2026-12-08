using System.Globalization;
using System.Text.Json;

namespace Strongthium.MusicId.AcoustId;

/// <summary>How far the replay has got, saved after each batch of days in <c>state/progress.json</c>.</summary>
public sealed record ReplayProgress(int Format, string Codec, DateOnly? Through, long Links)
{
    public const int CurrentFormat = 1;
}

/// <summary>What the replay is doing, for the status.</summary>
public sealed record ReplayStep(DateOnly Day, double Fraction, string Message);

/// <summary>
/// Rolls AcoustID's daily files into music-id's own tables, day by day, keeping the newest row of every key:
/// <list type="bullet">
/// <item><c>state/tracks.bin</c>, <c>fingerprints.bin</c> and <c>links.bin</c>: every track, fingerprint and link,
/// with their merges, submission counts, creation times and disabled flags, indexed by AcoustID's ids;</item>
/// <item><c>archive/</c>: every fingerprint's values, encoded and checked (<see cref="Archive"/>);</item>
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

        tracks = new RecordFile<TrackState>(Path.Combine(stateFolder, "tracks.bin"));
        fingerprints = new RecordFile<FingerprintState>(Path.Combine(stateFolder, "fingerprints.bin"));
        links = new RecordFile<LinkState>(Path.Combine(stateFolder, "links.bin"));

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

    void ApplySmallTables(AcoustIdDay day, List<int> tracksTouched, List<int> fingerprintsTouched, List<int> linksTouched, CancellationToken cancel)
    {
        DailyFiles.ReadLines(day.File("track"), line =>
        {
            var row = TrackRow.Parse(line.Span);
            if (row.Id <= 0) throw new InvalidDataException($"A track row of {day.Day:yyyy-MM-dd} has no id.");
            tracks.EnsureCapacity(row.Id);
            tracks[row.Id] = new TrackState { Gid = row.Gid.ToGid(), NewId = row.NewId, Created = row.Created };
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
        tracks.Flush();
        fingerprints.Flush();
        links.Flush();
        through = day;
        var path = ProgressPath(folder);
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(new ReplayProgress(ReplayProgress.CurrentFormat, codec.Id, day, linkCount), Json.Options));
        File.Move(path + ".new", path, overwrite: true);
    }

    // The tables, for building the index once the replay is saved.
    internal RecordFile<TrackState> Tracks => tracks;
    internal RecordFile<FingerprintState> Fingerprints => fingerprints;
    internal RecordFile<LinkState> Links => links;
    internal long LinkCount => linkCount;
    internal string ArchiveFolder => archiveFolder;
    internal FingerprintCodec Codec => codec;

    public void Dispose()
    {
        foreach (var writer in writers) writer.Dispose();
        tracks.Dispose();
        fingerprints.Dispose();
        links.Dispose();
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
