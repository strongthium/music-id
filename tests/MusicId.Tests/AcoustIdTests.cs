using System.IO.Compression;
using System.Text;
using Strongthium.MusicId.AcoustId;

namespace Strongthium.MusicId.Tests;

/// <summary>Chromaprint's format, AcoustID's scoring, the codec, the replay of made-up days and the search.</summary>
public sealed class AcoustIdTests
{
    // Chromaprint's own compressor tests give these bytes (algorithm 0) for these fingerprints.
    [Theory]
    [InlineData(new uint[] { 1 }, new byte[] { 0, 0, 0, 1, 0x01 })]
    [InlineData(new uint[] { 7 }, new byte[] { 0, 0, 0, 1, 0x49, 0x00 })]
    [InlineData(new uint[] { 1 << 6 }, new byte[] { 0, 0, 0, 1, 0x07, 0x00 })]
    [InlineData(new uint[] { 1 << 8 }, new byte[] { 0, 0, 0, 1, 0x07, 0x02 })]
    [InlineData(new uint[] { 1, 0 }, new byte[] { 0, 0, 0, 2, 0x41, 0x00 })]
    public void Reads_and_writes_Chromaprint_compressed_fingerprints(uint[] values, byte[] bytes)
    {
        var text = Chromaprint.Encode(values, algorithm: 0);
        Assert.Equal(Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'), text);
        Assert.Equal(values, Chromaprint.Decode(text, out var algorithm));
        Assert.Equal(0, algorithm);
    }

    [Fact]
    public void Chromaprint_round_trips_any_values_and_refuses_damaged_ones()
    {
        var song = Song(1, 900);
        var text = Chromaprint.Encode(song);
        Assert.Equal(song, Chromaprint.Decode(text, out var algorithm));
        Assert.Equal(Chromaprint.DefaultAlgorithm, algorithm);
        Assert.Equal(new uint[] { uint.MaxValue, 0, 0x80000000 }, Chromaprint.Decode(Chromaprint.Encode([uint.MaxValue, 0, 0x80000000]), out _));
        Assert.Throws<FormatException>(() => Chromaprint.Decode(text[..(text.Length / 2)], out _));
        Assert.Throws<FormatException>(() => Chromaprint.Decode("not base64!", out _));
    }

    [Fact]
    public void Query_terms_skip_silence_and_duplicates_and_start_80_values_in()
    {
        var song = Song(2, 400);
        var terms = Matching.ExtractQuery(song);
        Assert.Equal(song.Skip(80).Select(v => v & Matching.TermMask).Distinct().Take(120), terms);

        // Short: starts early enough to take 120 values if it can.
        var shortSong = Song(3, 150);
        Assert.Equal(shortSong.Skip(30).Select(v => v & Matching.TermMask).Distinct().Take(120), Matching.ExtractQuery(shortSong));

        var silent = Enumerable.Repeat(Matching.Silence, 300).ToArray();
        Assert.Empty(Matching.ExtractQuery(silent));
    }

    [Fact]
    public void Scores_as_AcoustID_does()
    {
        var song = Song(4, 200);
        Assert.Equal(1f, Matching.Compare(song, song));

        // One bit wrong in every other value: 100 bits of 6,400.
        var noisy = (uint[])song.Clone();
        for (int i = 0; i < noisy.Length; i += 2) noisy[i] ^= 1u << (i % 32);
        Assert.Equal((float)(1.0 - 2.0 * 100 / 6400), Matching.Compare(song, noisy));

        // The same song 20 values later scores 1: the overlap is the whole of the shorter one. With 20 other values
        // after it, the overlap is 180 of 200.
        Assert.Equal(1f, Matching.Compare(song, song[20..]));
        Assert.Equal(0.9f, Matching.Compare(song, song[20..].Concat(Song(99, 20)).ToArray()));

        // Too far apart for the 80-value limit, unless there is none.
        Assert.Equal(0f, Matching.Compare(song, []));
        Assert.True(Matching.Compare(song[..100].Concat(song).ToArray(), song) < 0.4f);
        Assert.True(Matching.Compare(song[..100].Concat(song).ToArray(), song, maxOffset: 0) > 0.6f);

        // Unrelated songs score nothing, and neither does silence against a song.
        Assert.True(Matching.Compare(song, Song(5, 200)) < 0.2f);
        Assert.True(Matching.Compare(Enumerable.Repeat(Matching.Silence, 200).ToArray(), song) < 0.2f);
    }

    [Fact]
    public void The_codec_loses_nothing()
    {
        var codec = FingerprintCodec.Default;
        Assert.Equal(16, codec.Id.Length);
        var random = new Random(6);
        var samples = new List<uint[]> { Array.Empty<uint>(), new uint[] { 0 }, new uint[] { uint.MaxValue }, Song(7, 948), Song(8, 1), Enumerable.Range(0, 500).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray() };
        foreach (var values in samples)
        {
            var bytes = codec.Encode(values);
            Assert.Equal(values, codec.Decode(bytes, values.Length));
        }
        Assert.True(codec.Encode(Song(9, 900)).Length < 900 * 4, "a fingerprint should take less than its raw size");
        Assert.Equal(codec.Id, FingerprintCodec.FromBytes(codec.ToBytes()).Id);
    }

    [Fact]
    public void The_archive_keeps_fingerprints_of_any_length()
    {
        using var work = new WorkFolder();
        var codec = FingerprintCodec.Default;
        var songs = new[] { Song(11, 1), Song(12, 948), Song(13, 70_000) };   // some 2011 fingerprints run to hours
        var locations = new List<ulong>();
        int segment = 0;
        using (var writer = new ArchiveWriter(work.Path, () => ++segment))
        {
            var check = new uint[70_000];
            foreach (var song in songs) locations.Add(writer.Add(codec, song, check));
        }
        Assert.True(Archive.Split(locations[2]).Size > ushort.MaxValue);
        using var reader = new ArchiveReader(work.Path, codec);
        for (int i = 0; i < songs.Length; i++)
        {
            var values = new uint[songs[i].Length];
            reader.Read(locations[i], values);
            Assert.Equal(songs[i], values);
        }
        Assert.Equal((4095, 0xFFFFFFFFL, 0xFFFFF), Archive.Split(Archive.Location(4095, 0xFFFFFFFFL, 0xFFFFF)));
    }

    [Fact]
    public unsafe void Elias_Fano_lists_read_back()
    {
        var random = new Random(10);
        var writer = new BitWriter();
        var lists = new List<(int[] Docs, long Universe, long At)>();
        foreach (var (count, universe) in new[] { (1, 1L), (1, 1000L), (5, 5L), (100, 100_000L), (3000, 4000L), (2, 1L << 30) })
        {
            var docs = Enumerable.Range(0, count).Select(_ => random.Next((int)Math.Min(universe, int.MaxValue))).Distinct().Order().ToArray();
            long at = writer.Position;
            EliasFano.Write(writer, docs, universe);
            Assert.Equal(at + EliasFano.Size(docs.Length, universe), writer.Position);
            lists.Add((docs, universe, at));
        }
        var bytes = writer.Finish().ToArray().Concat(new byte[16]).ToArray();
        fixed (byte* pointer = bytes)
            foreach (var (docs, universe, at) in lists)
            {
                var read = new int[docs.Length];
                EliasFano.Read(pointer, at, docs.Length, universe, read);
                Assert.Equal(docs, read);
            }
    }

    // Made-up AcoustID tracks: 1 and 2 are the same song (2 merged into 1 on day 2), 3 has a link that is disabled on
    // day 3, 4 never has a link, 5 gets its first link on day 3.
    internal static readonly Guid Track1 = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    static readonly Guid Track2 = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");
    internal static readonly Guid Track3 = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000003");
    internal static readonly Guid Track4 = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000004");
    static readonly Guid Track5 = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000005");
    internal static readonly Guid RecordingA = Guid.Parse("bbbbbbbb-0000-4000-8000-00000000000a");
    internal static readonly Guid RecordingB = Guid.Parse("bbbbbbbb-0000-4000-8000-00000000000b");
    static readonly Guid RecordingC = Guid.Parse("bbbbbbbb-0000-4000-8000-00000000000c");
    static readonly Guid RecordingE = Guid.Parse("bbbbbbbb-0000-4000-8000-00000000000e");
    static readonly DateOnly Day1 = new(2011, 8, 19);

    /// <summary>Writes the made-up days. <paramref name="recordings"/> can put other MBIDs in the place of the made-up
    /// recordings, such as ones in the made-up MusicBrainz export.</summary>
    internal static void WriteDays(string downloads, int days, IReadOnlyDictionary<Guid, Guid>? recordings = null)
    {
        Guid Recording(Guid made) => recordings is not null && recordings.TryGetValue(made, out var other) ? other : made;
        var rows = new Dictionary<(int Day, string Table), List<string>>();
        void Row(int day, string table, string json)
        {
            if (!rows.TryGetValue((day, table), out var list)) rows[(day, table)] = list = [];
            list.Add(json);
        }
        string Fp(int id, uint[] values, int length) => $"{{\"id\":{id},\"fingerprint\":[{string.Join(",", values.Select(v => unchecked((int)v)))}],\"length\":{length},\"created\":\"2011-08-19T10:00:00.5+00:00\"}}";

        Row(1, "track", $"{{\"id\":1,\"gid\":\"{Track1}\",\"created\":\"2011-08-19T10:00:00.123456+00:00\"}}");
        Row(1, "track", $"{{\"id\":2,\"gid\":\"{Track2}\",\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(1, "track", $"{{\"id\":3,\"gid\":\"{Track3}\",\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(1, "track", $"{{\"id\":4,\"gid\":\"{Track4}\",\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(1, "track", $"{{\"id\":5,\"gid\":\"{Track5}\",\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(1, "fingerprint", Fp(10, Song(100, 900), 200));
        Row(1, "fingerprint", Fp(11, Song(200, 700), 180));
        Row(1, "fingerprint", Fp(12, Song(300, 900), 240));
        Row(1, "fingerprint", Fp(13, Song(400, 900), 210));
        Row(1, "track_fingerprint", "{\"track_id\":1,\"fingerprint_id\":10,\"submission_count\":4,\"created\":\"2011-08-19T10:00:00+00:00\"}");
        Row(1, "track_fingerprint", "{\"track_id\":2,\"fingerprint_id\":11,\"submission_count\":1,\"created\":\"2011-08-19T10:00:00+00:00\"}");
        Row(1, "track_fingerprint", "{\"track_id\":3,\"fingerprint_id\":12,\"submission_count\":2,\"created\":\"2011-08-19T10:00:00+00:00\"}");
        Row(1, "track_fingerprint", "{\"track_id\":4,\"fingerprint_id\":13,\"submission_count\":1,\"created\":\"2011-08-19T10:00:00+00:00\"}");
        Row(1, "track_mbid", $"{{\"track_id\":1,\"mbid\":\"{Recording(RecordingA)}\",\"submission_count\":3,\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(1, "track_mbid", $"{{\"track_id\":2,\"mbid\":\"{Recording(RecordingB)}\",\"submission_count\":1,\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(1, "track_mbid", $"{{\"track_id\":3,\"mbid\":\"{Recording(RecordingC)}\",\"submission_count\":2,\"created\":\"2011-08-19T10:00:00+00:00\"}}");

        // Day 2: track 2 is merged into 1, and 5 gets a fingerprint.
        Row(2, "track", $"{{\"id\":2,\"gid\":\"{Track2}\",\"new_id\":1,\"created\":\"2011-08-19T10:00:00+00:00\"}}");
        Row(2, "fingerprint", Fp(14, Song(500, 900), 300));
        Row(2, "track_fingerprint", "{\"track_id\":5,\"fingerprint_id\":14,\"submission_count\":1,\"created\":\"2011-08-20T10:00:00+00:00\"}");

        // Day 3: track 3's link is disabled, and 5 gets its first.
        Row(3, "track_mbid", $"{{\"track_id\":3,\"mbid\":\"{Recording(RecordingC)}\",\"submission_count\":2,\"disabled\":true,\"created\":\"2011-08-19T10:00:00+00:00\",\"updated\":\"2011-08-21T10:00:00+00:00\"}}");
        Row(3, "track_mbid", $"{{\"track_id\":5,\"mbid\":\"{Recording(RecordingE)}\",\"submission_count\":1,\"created\":\"2011-08-21T10:00:00+00:00\"}}");

        for (int day = 1; day <= days; day++)
        {
            var date = Day1.AddDays(day - 1);
            var folder = Path.Combine(downloads, "acoustid", $"{date:yyyy}", $"{date:yyyy-MM}");
            Directory.CreateDirectory(folder);
            foreach (var table in new[] { "track", "fingerprint", "track_fingerprint", "track_mbid", "meta", "track_meta", "track_puid" })
            {
                var path = Path.Combine(folder, $"{date:yyyy-MM-dd}-{table}-update.jsonl.gz");
                using var gzip = new GZipStream(File.Create(path), CompressionLevel.Fastest);
                var text = rows.TryGetValue((day, table), out var list) ? string.Join("\n", list) + "\n" : "";
                gzip.Write(Encoding.UTF8.GetBytes(text));
            }
        }
    }

    [Fact]
    public void Replays_the_days_and_finds_every_fingerprint()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var data = Path.Combine(work.Path, "data");
        WriteDays(downloads, 3);
        Assert.True(AcoustIdFolder.HasWork(data, downloads));

        var index = AcoustIdFolder.Build(data, downloads, null, TestContext.Current.CancellationToken);
        Assert.NotNull(index);
        Assert.False(AcoustIdFolder.HasWork(data, downloads));
        using var store = new AcoustIdStore(index!, AcoustIdFolder.ArchiveFolder(data));
        var manifest = store.Manifest;
        Assert.Equal(Day1.AddDays(2), manifest.Through);
        Assert.Equal(5, manifest.Fingerprints);
        Assert.Equal(5, manifest.AllTracks);
        Assert.Equal(1, manifest.MergedTracks);
        Assert.Equal(4, manifest.AllLinks);      // the disabled one is kept in the tables
        Assert.Equal(1, manifest.DisabledLinks);
        Assert.Equal(4, manifest.Tracks);        // 1 (with 2 merged in), 3, 4 and 5
        Assert.Equal(5, manifest.Docs);          // every fingerprint, linked or not

        // A noisy copy of track 2's fingerprint finds track 1, which it was merged into, with both their recordings.
        var match = Assert.Single(store.Search(Noisy(Song(200, 700), 11), 180));
        Assert.Equal(Track1, match.AcoustId);
        Assert.Equal(11, match.FingerprintId);
        Assert.True(match.Score is > 0.8f and < 1f);
        Assert.Equal(new[] { (RecordingA, 3), (RecordingB, 1) }, match.Recordings);

        // The exact fingerprint scores 1; a song length more than 7 seconds off doesn't count.
        Assert.Equal(1f, Assert.Single(store.Search(Song(100, 900), 200)).Score);
        Assert.Single(store.Search(Song(100, 900), 207));
        Assert.Empty(store.Search(Song(100, 900), 208));
        Assert.Single(store.Search(Song(100, 900), null));

        // Track 5 gained a link on day 3; track 3 lost its link and track 4 never had one, but their AcoustIDs are found.
        Assert.Equal(new[] { (RecordingE, 1) }, Assert.Single(store.Search(Song(500, 900), 300)).Recordings);
        var unlinked = Assert.Single(store.Search(Song(300, 900), 240));
        Assert.Equal(Track3, unlinked.AcoustId);
        Assert.Empty(unlinked.Recordings);
        Assert.Equal(Track4, Assert.Single(store.Search(Song(400, 900), 210)).AcoustId);
        Assert.Empty(store.Search(Song(600, 900), null));
    }

    [Fact]
    public void The_store_matches_as_the_reference_index_does()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var data = Path.Combine(work.Path, "data");
        WriteDays(downloads, 3);
        var built = AcoustIdFolder.Build(data, downloads, null, TestContext.Current.CancellationToken);
        using var store = new AcoustIdStore(built!, AcoustIdFolder.ArchiveFolder(data));

        // The fingerprints as the days give them, put into the reference in the store's doc order, with its tracks and
        // fingerprint ids. The archive has to give back exactly what was replayed.
        var made = new Dictionary<int, (uint[] Values, int Length)>
        {
            [10] = (Song(100, 900), 200),
            [11] = (Song(200, 700), 180),
            [12] = (Song(300, 900), 240),
            [13] = (Song(400, 900), 210),
            [14] = (Song(500, 900), 300),
        };
        var reference = new MemoryFingerprintIndex();
        for (int doc = 0; doc < store.Docs; doc++)
        {
            var (values, length) = made[store.FingerprintId(doc)];
            Assert.Equal(length, store.Length(doc));
            var read = new uint[store.Count(doc)];
            store.Read(doc, read);
            Assert.Equal(values, read);
            Assert.Equal(doc, reference.Add(store.Track(doc), length, values, store.FingerprintId(doc)));
        }

        // Every song whole, noisy, started later and cut short, and one that isn't there, at several lengths.
        var queries = made.Values
            .SelectMany(song => new[] { song.Values, Noisy(song.Values, 21), song.Values[30..], Noisy(song.Values[..400], 22) })
            .Append(Song(600, 900));
        int found = 0;
        foreach (var query in queries)
        {
            var terms = Matching.ExtractQuery(query);
            Dictionary<int, int> storeHits = [], referenceHits = [];
            store.CountHits(terms, storeHits);
            reference.CountHits(terms, referenceHits);
            Assert.Equal(referenceHits.OrderBy(pair => pair.Key), storeHits.OrderBy(pair => pair.Key));

            foreach (var duration in new int?[] { null, 180, 200, 207, 300 })
            {
                var expected = FingerprintMatcher.Match(reference, query, duration);
                Assert.Equal(expected, FingerprintMatcher.Match(store, query, duration));
                found += expected.Count;
            }
        }
        Assert.True(found > 20, "the queries should find something");
    }

    [Fact]
    public void A_replay_continues_where_it_stopped()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var data = Path.Combine(work.Path, "data");
        WriteDays(downloads, 2);
        var first = AcoustIdFolder.Build(data, downloads, null, TestContext.Current.CancellationToken);
        Assert.Equal(Day1.AddDays(1), AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(data))!.Through);
        using (var store = new AcoustIdStore(first!, AcoustIdFolder.ArchiveFolder(data)))
        {
            Assert.Empty(Assert.Single(store.Search(Song(500, 900), 300)).Recordings);       // no link yet
            Assert.NotEmpty(Assert.Single(store.Search(Song(300, 900), 240)).Recordings);    // not yet disabled
        }

        WriteDays(downloads, 3);
        Assert.True(AcoustIdFolder.HasWork(data, downloads));
        var second = AcoustIdFolder.Build(data, downloads, null, TestContext.Current.CancellationToken);
        Assert.NotEqual(first, second);
        using var after = new AcoustIdStore(second!, AcoustIdFolder.ArchiveFolder(data));
        Assert.Equal(Day1.AddDays(2), after.Manifest.Through);
        Assert.Equal(5, after.Manifest.Fingerprints);
        Assert.NotEmpty(Assert.Single(after.Search(Song(500, 900), 300)).Recordings);
        Assert.Empty(Assert.Single(after.Search(Song(300, 900), 240)).Recordings);
        Assert.Equal(second, AcoustIdFolder.Current(data));
        Assert.Equal(first, Path.GetDirectoryName(second));   // the new days are a patch of the index
        AcoustIdFolder.RemoveOld(data, second);
        Assert.True(Directory.Exists(first));
    }

    [Fact]
    public void The_server_replays_downloaded_days_opens_the_index_and_reports_it()
    {
        using var work = new WorkFolder();
        var settings = new Settings { DataFolder = Path.Combine(work.Path, "data"), Downloads = Path.Combine(work.Path, "downloads"), AcoustIdFrom = null };
        WriteDays(settings.DownloadsFolder, 3);
        var state = new ServerState();
        using (var data = new DataManager(settings, state, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
        {
            data.Load();
            Assert.Null(state.AcoustId);
            Assert.True(data.BuildIfNewer(TestContext.Current.CancellationToken));
            Assert.NotNull(state.AcoustId);
            Assert.Equal(new AcoustIdData(Day1.AddDays(2), 5), state.Data.AcoustId);   // every fingerprint, linked or not
            Assert.False(state.Data.Ready);   // no MusicBrainz export
            Assert.True(state.Data.LastRefresh!.Ok);
            Assert.False(data.BuildIfNewer(TestContext.Current.CancellationToken));   // nothing new
        }

        // A new start opens the index built before.
        var again = new ServerState();
        using var restarted = new DataManager(settings, again, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        restarted.Load();
        Assert.Equal(Day1.AddDays(2), again.Data.AcoustId?.Through);
    }

    [Fact]
    public void A_day_missing_a_table_stops_the_replay_before_it()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        WriteDays(downloads, 3);
        File.Delete(Path.Combine(downloads, "acoustid", "2011", "2011-08", "2011-08-20-track_mbid-update.jsonl.gz"));
        Assert.Equal(new[] { Day1 }, DailyFiles.Find(downloads, null).Select(day => day.Day));
        Assert.Empty(DailyFiles.Find(downloads, Day1));
    }

    [Fact]
    public void Times_keep_whole_seconds_in_UTC()
    {
        Assert.Equal(1313750775u, DailyFiles.Seconds("2011-08-19T10:46:15.966851+00:00"u8));
        Assert.Equal(1313750775u, DailyFiles.Seconds("2011-08-19T12:46:15+02:00"u8));
        Assert.Equal(1313750775u, DailyFiles.Seconds("2011-08-19T10:46:15"u8));
    }

    /// <summary>A made-up fingerprint: each of the 16 classifiers changes level now and then, as real ones do.</summary>
    internal static uint[] Song(int seed, int count)
    {
        var random = new Random(seed);
        var values = new uint[count];
        uint v = (uint)random.NextInt64(1L << 32);
        for (int i = 0; i < count; i++)
        {
            for (int k = 0; k < 16; k++)
                if (random.Next(5) == 0) v = (v & ~(3u << (2 * k))) | ((uint)random.Next(4) << (2 * k));
            values[i] = v;
        }
        return values;
    }

    /// <summary>The fingerprint with a bit wrong in about one value in three.</summary>
    internal static uint[] Noisy(uint[] values, int seed)
    {
        var random = new Random(seed);
        return values.Select(v => random.Next(3) == 0 ? v ^ (1u << random.Next(32)) : v).ToArray();
    }
}
