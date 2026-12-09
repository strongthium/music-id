using System.IO.Compression;
using System.Text;
using Strongthium.MusicId.AcoustId;

namespace Strongthium.MusicId.Tests;

/// <summary>
/// The daily patch: an index brought up to date with a patch has to answer exactly as one built in full from the same
/// days, and so does the index a patch is rolled into, again and again, with tables that say the same as a full build's.
/// </summary>
public sealed class PatchTests
{
    static readonly DateOnly Day1 = new(2011, 8, 19);
    static readonly string[] Lists = ["counts.bin", "directory.bin", "terms.bin"];

    [Theory]
    [InlineData(1, 1, 12)]
    [InlineData(2, 4, 12)]
    [InlineData(3, 9, 14)]
    [InlineData(4, 2, 10)]
    public void A_patched_index_answers_as_one_built_in_full_and_rolls_in_without_writing_its_lists_again(int seed, int split, int days)
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new Simulation(seed);
        simulation.Write(downloads, days);
        var cancel = TestContext.Current.CancellationToken;

        // Built in full through the split day, then patched twice: halfway, then to the end.
        var patched = Path.Combine(work.Path, "patched");
        var index = AcoustIdFolder.Build(patched, downloads, null, cancel, Day1.AddDays(split - 1));
        Assert.False(IsPatch(index!));
        var halfway = Day1.AddDays((split + days) / 2 - 1);
        var first = AcoustIdFolder.Build(patched, downloads, null, cancel, halfway);
        Assert.True(IsPatch(first!));
        Assert.Equal(halfway, Manifest(patched, first!).Through);
        var last = AcoustIdFolder.Build(patched, downloads, null, cancel);
        Assert.True(IsPatch(last!));
        Assert.Equal(Path.GetDirectoryName(first), Path.GetDirectoryName(last));   // the same index, a new patch
        Assert.Equal(last, AcoustIdFolder.Current(patched));

        var full = Path.Combine(work.Path, "full");
        var built = AcoustIdFolder.Build(full, downloads, null, cancel, Day1.AddDays(days - 1))!;
        Assert.False(IsPatch(built));

        using (var patchedStore = new AcoustIdStore(last!, AcoustIdFolder.ArchiveFolder(patched)))
        using (var fullStore = new AcoustIdStore(built, AcoustIdFolder.ArchiveFolder(full)))
        {
            Assert.Equal(fullStore.Manifest.Through, patchedStore.Manifest.Through);
            Assert.Equal(fullStore.Manifest.Docs, patchedStore.Manifest.Docs);
            Assert.Equal(fullStore.Manifest.Fingerprints, patchedStore.Manifest.Fingerprints);
            Assert.True(patchedStore.PatchManifest!.NewDocs > 0);
            SameAnswers(simulation, fullStore, patchedStore);
        }

        // Rolled in, the patch makes an index that says what a full build says, and the old index and patch keep only
        // their term lists, which the new one reads.
        var rolled = AcoustIdFolder.RollIn(patched, null, cancel)!;
        Assert.False(IsPatch(rolled));
        Assert.Equal(rolled, AcoustIdFolder.Current(patched));
        SameIndex(simulation, full, built, patched, rolled);
        AcoustIdFolder.RemoveOld(patched, rolled);
        Assert.Equal(Lists, Directory.EnumerateFiles(Path.GetDirectoryName(last)!).Select(Path.GetFileName).Order());
        Assert.Equal(Lists, Directory.EnumerateFiles(last!).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.EnumerateFiles(AcoustIdChanges.Folder(AcoustIdFolder.Root(patched))));
        SameIndex(simulation, full, built, patched, rolled);

        // Patched and rolled in again, and again, its newest term lists merged as they pile up: always as a full build.
        string current = rolled;
        int merges = 0;
        for (int round = 1; round <= 4; round++)
        {
            simulation.Write(downloads, days + 2 * round);
            var again = AcoustIdFolder.Build(patched, downloads, null, cancel)!;
            Assert.True(IsPatch(again));
            Assert.Equal(current, Path.GetDirectoryName(again));
            var fresh = Path.Combine(work.Path, $"fresh{round}");
            var rebuilt = AcoustIdFolder.Build(fresh, downloads, null, cancel)!;
            Assert.False(IsPatch(rebuilt));
            using (var againStore = new AcoustIdStore(again, AcoustIdFolder.ArchiveFolder(patched)))
            using (var rebuiltStore = new AcoustIdStore(rebuilt, AcoustIdFolder.ArchiveFolder(fresh)))
                SameAnswers(simulation, rebuiltStore, againStore);

            current = AcoustIdFolder.RollIn(patched, null, cancel)!;
            Assert.False(IsPatch(current));
            AcoustIdFolder.RemoveOld(patched, current);
            SameIndex(simulation, fresh, rebuilt, patched, current);
            using var store = new AcoustIdStore(current, AcoustIdFolder.ArchiveFolder(patched));
            Assert.InRange(store.SegmentCount, 1, IndexRoll.MaxSegments);
            merges += store.BaseManifest.Segments!.Count(s => s.Folder.Contains("/segment-"));
        }
        Assert.True(merges > 0, "the newest term lists should have been merged at least once");
    }

    [Fact]
    public void A_merge_undone_is_built_in_full_and_still_answers_the_same()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        // The first made-up days that undo a merge.
        var simulation = Enumerable.Range(1, 50).Select(seed => new Simulation(seed) { Unmerges = true })
            .First(s => { s.Write(Path.Combine(work.Path, "try"), 10); return s.Undone > 0; });
        simulation.Write(downloads, 10);
        var cancel = TestContext.Current.CancellationToken;

        var patched = Path.Combine(work.Path, "patched");
        AcoustIdFolder.Build(patched, downloads, null, cancel, Day1.AddDays(2));
        var last = AcoustIdFolder.Build(patched, downloads, null, cancel)!;
        Assert.False(IsPatch(last));   // the undone merge can't be patched
        var full = Path.Combine(work.Path, "full");
        var built = AcoustIdFolder.Build(full, downloads, null, cancel)!;
        using var a = new AcoustIdStore(last, AcoustIdFolder.ArchiveFolder(patched));
        using var b = new AcoustIdStore(built, AcoustIdFolder.ArchiveFolder(full));
        SameAnswers(simulation, b, a);
    }

    [Fact]
    public void An_index_from_before_patches_gets_their_tables_and_a_broken_patch_is_made_again()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new Simulation(11);
        simulation.Write(downloads, 6);
        var cancel = TestContext.Current.CancellationToken;
        var data = Path.Combine(work.Path, "data");
        var index = AcoustIdFolder.Build(data, downloads, null, cancel, Day1.AddDays(2))!;

        // As an older music-id left it: no update tables, and no changes saved.
        foreach (var file in Directory.EnumerateFiles(index, "update*")) File.Delete(file);
        Directory.Delete(AcoustIdChanges.Folder(AcoustIdFolder.Root(data)), recursive: true);
        var patch = AcoustIdFolder.Build(data, downloads, null, cancel)!;
        Assert.True(IsPatch(patch));
        Assert.Equal(index, Path.GetDirectoryName(patch));

        // A patch that can't be opened is dropped, and the next refresh makes it again.
        File.WriteAllText(Path.Combine(patch, "dead.bin"), "x");
        var settings = new Settings { DataFolder = data, Downloads = downloads, AcoustIdFrom = null };
        var state = new ServerState();
        using (var manager = new DataManager(settings, state, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
        {
            manager.Load();
            Assert.Equal(index, state.AcoustId!.Folder);
            Assert.True(AcoustIdFolder.HasWork(data, downloads));
            Assert.True(manager.BuildIfNewer(cancel));
            Assert.True(IsPatch(state.AcoustId!.Folder));
            Assert.Equal(Day1.AddDays(5), state.Data.AcoustId!.Through);
        }
    }

    [Fact]
    public void Data_replayed_before_tags_were_kept_has_them_caught_up_and_answers_as_a_full_build()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new Simulation(21);
        simulation.Write(downloads, 6);
        var cancel = TestContext.Current.CancellationToken;
        var data = Path.Combine(work.Path, "data");
        var index = AcoustIdFolder.Build(data, downloads, null, cancel)!;

        // As an older music-id left it: no tags in the replay or the index.
        var root = AcoustIdFolder.Root(data);
        var progress = AcoustIdReplay.ReadProgress(root)!;
        File.WriteAllText(AcoustIdReplay.ProgressPath(root), System.Text.Json.JsonSerializer.Serialize(
            new ReplayProgress(progress.Format, progress.Codec, progress.Through, progress.Links), AcoustIdReplay.Json.Options));
        Directory.Delete(Path.Combine(root, "tags"), recursive: true);
        File.Delete(Path.Combine(root, "state", "track-tags.bin"));
        File.Delete(Path.Combine(root, "state", "meta-locations.bin"));
        File.Delete(Path.Combine(index, IndexTables.TagsFile));
        var manifestPath = Path.Combine(index, AcoustIdManifest.FileName);
        var manifest = System.Text.Json.JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(manifestPath), AcoustIdReplay.Json.Options)!;
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(manifest with { TagsComplete = false }, AcoustIdReplay.Json.Options));

        // Nothing new yet: the tags of the days replayed are read, and the index takes them.
        Assert.Equal(index, AcoustIdFolder.Build(data, downloads, null, cancel));
        Assert.True(AcoustIdReplay.ReadProgress(root)!.TagsComplete);
        var full = Path.Combine(work.Path, "full");
        var built = AcoustIdFolder.Build(full, downloads, null, cancel)!;
        using (var a = new AcoustIdStore(built, AcoustIdFolder.ArchiveFolder(full)))
        using (var b = new AcoustIdStore(index, AcoustIdFolder.ArchiveFolder(data)))
        {
            Assert.True(b.Manifest.TagsComplete);
            SameAnswers(simulation, a, b);
        }

        // And new days are patched with theirs.
        simulation.Write(downloads, 9);
        var patch = AcoustIdFolder.Build(data, downloads, null, cancel)!;
        Assert.True(IsPatch(patch));
        var again = AcoustIdFolder.Build(Path.Combine(work.Path, "again"), downloads, null, cancel)!;
        using var c = new AcoustIdStore(again, AcoustIdFolder.ArchiveFolder(Path.Combine(work.Path, "again")));
        using var d = new AcoustIdStore(patch, AcoustIdFolder.ArchiveFolder(data));
        SameAnswers(simulation, c, d);
    }

    /// <summary>
    /// An index rolled in says what one built in full says, though it numbers things differently: the same fingerprints
    /// searched, each with the same values under the same AcoustID and recordings; every AcoustID track answered by the
    /// same AcoustID, with the same links before combining; the same fingerprints and links left loose; and the same
    /// answers. An AcoustID a roll-in keeps with neither fingerprints nor links counts as none.
    /// </summary>
    static void SameIndex(Simulation simulation, string expectedData, string expected, string actualData, string actual)
    {
        using var a = new AcoustIdStore(expected, AcoustIdFolder.ArchiveFolder(expectedData));
        using var b = new AcoustIdStore(actual, AcoustIdFolder.ArchiveFolder(actualData));
        Assert.Equal((a.Manifest.Through, a.Manifest.Docs, a.Manifest.Links, a.Manifest.Fingerprints, a.Manifest.AllTracks, a.Manifest.MergedTracks, a.Manifest.AllLinks, a.Manifest.DisabledLinks),
            (b.Manifest.Through, b.Manifest.Docs, b.Manifest.Links, b.Manifest.Fingerprints, b.Manifest.AllTracks, b.Manifest.MergedTracks, b.Manifest.AllLinks, b.Manifest.DisabledLinks));

        var x = Searched(a);
        var y = Searched(b);
        Assert.Equal(x.Keys.Order(), y.Keys.Order());
        foreach (var (id, d) in x)
        {
            int e = y[id];
            Assert.Equal((a.AcoustIdOf(a.Track(d)), a.Length(d), a.Count(d)), (b.AcoustIdOf(b.Track(e)), b.Length(e), b.Count(e)));
            Assert.Equal(a.Recordings(a.Track(d)), b.Recordings(b.Track(e)));
            Assert.Equal(a.Submitted(a.Track(d)), b.Submitted(b.Track(e)));
            uint[] u = new uint[a.Count(d)], v = new uint[b.Count(e)];
            a.Read(d, u);
            b.Read(e, v);
            Assert.Equal(u, v);
        }

        var used = new HashSet<int>();
        for (int d = 0; d < b.Docs; d++) if (b.IsLive(d)) used.Add(b.Track(d));
        var p = Tables(expected, null);
        var q = Tables(actual, used);
        Assert.Equal(p.Docs, q.Docs);
        Assert.Equal(p.Loose, q.Loose);
        int tracks = Math.Max(p.TrackOf.Length, q.TrackOf.Length);
        for (int t = 0; t < tracks; t++)
            Assert.Equal(t < p.TrackOf.Length ? p.TrackOf[t] : null, t < q.TrackOf.Length ? q.TrackOf[t] : null);
        SameAnswers(simulation, a, b);
    }

    static Dictionary<int, int> Searched(AcoustIdStore store)
    {
        var docs = new Dictionary<int, int>();
        for (int d = 0; d < store.Docs; d++)
            if (store.IsLive(d)) docs.Add(store.FingerprintId(d), d);
        return docs;
    }

    /// <summary>What an index's tables for patches say, in its own numbering's stead: for each AcoustID track, the
    /// AcoustID answering for it and its links before combining; the fingerprints searched; and those left loose.</summary>
    static (string?[] TrackOf, int[] Docs, int[] Loose) Tables(string folder, HashSet<int>? used)
    {
        var tracks = IndexRoll.ReadRecords<IndexTrack>(Path.Combine(folder, "tracks.bin"));
        var trackOf = IndexRoll.ReadInts(Path.Combine(folder, "update-tracks.bin"));
        var docOf = IndexRoll.ReadInts(Path.Combine(folder, "update-docs.bin"));
        var loose = IndexRoll.ReadInts(Path.Combine(folder, "update-loose.bin"));
        var sources = IndexRoll.ReadRecords<SourceLink>(Path.Combine(folder, "update-links.bin"))
            .GroupBy(s => s.IndexTrack)
            .ToDictionary(g => g.Key, g => string.Join(";", g.Select(s => $"{s.Track}/{s.Mbid.ToGuid()}/{s.SubmissionCount}").Order()));
        var said = new string?[trackOf.Length];
        for (int t = 0; t < trackOf.Length; t++)
        {
            int i = trackOf[t];
            if (i < 0) continue;
            var links = sources.GetValueOrDefault(i, "");
            if (used is not null && links.Length == 0 && !used.Contains(i)) continue;
            said[t] = $"{tracks[i].Id}:{tracks[i].Gid.ToGuid()}:{links}";
        }
        int fingerprints = loose[0];
        return (said, Enumerable.Range(0, docOf.Length).Where(id => docOf[id] >= 0).ToArray(),
            [.. loose.AsSpan(2, fingerprints).ToArray().Order(), -1, .. loose.AsSpan(2 + fingerprints).ToArray().Order()]);
    }

    [Fact]
    public void Days_in_music_ids_form_replay_to_the_tables_of_AcoustIDs_own_files()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new Simulation(31);
        simulation.Write(downloads, 9);
        var cancel = TestContext.Current.CancellationToken;
        var codec = FingerprintCodec.Default;

        var own = Path.Combine(work.Path, "own");
        var ownIndex = AcoustIdFolder.Build(own, downloads, null, cancel)!;

        // The same days, each written in music-id's form and replayed from that.
        var days = Path.Combine(work.Path, "days");
        Directory.CreateDirectory(days);
        long jsonBytes = 0, condensedBytes = 0;
        foreach (var day in DailyFiles.Find(downloads, null))
        {
            condensedBytes += CondensedDay.Write(day, Path.Combine(days, CondensedDay.FileName(day.Day)), codec, cancel);
            jsonBytes += Directory.EnumerateFiles(day.Folder, $"{day.Day:yyyy-MM-dd}-*").Sum(f => new FileInfo(f).Length);
        }
        var condensed = Path.Combine(work.Path, "condensed");
        using (var replay = new AcoustIdReplay(AcoustIdFolder.Root(condensed)))
            Assert.Equal(9, replay.Run([.. Directory.EnumerateFiles(days).Order().Select(f => new CondensedDay(f, codec))], null, cancel));
        var condensedIndex = AcoustIdFolder.Build(condensed, Path.Combine(work.Path, "nothing"), null, cancel)!;

        // The same tables: only where each archive keeps a fingerprint differs.
        foreach (var table in new[] { "tracks.bin", "links.bin", "track-tags.bin", "track-meta.bin", "track-updated.bin", "fingerprint-updated.bin", "meta-locations.bin" })
            Assert.True(File.ReadAllBytes(Path.Combine(AcoustIdFolder.Root(own), "state", table)).AsSpan()
                .SequenceEqual(File.ReadAllBytes(Path.Combine(AcoustIdFolder.Root(condensed), "state", table))), $"{table} differs");
        var a = IndexRoll.ReadRecords<FingerprintState>(Path.Combine(AcoustIdFolder.Root(own), "state", "fingerprints.bin"));
        var b = IndexRoll.ReadRecords<FingerprintState>(Path.Combine(AcoustIdFolder.Root(condensed), "state", "fingerprints.bin"));
        Assert.Equal(a.Length, b.Length);
        for (int i = 0; i < a.Length; i++) Assert.Equal(a[i] with { Location = 0 }, b[i] with { Location = 0 });
        Assert.Contains(IndexRoll.ReadInts(Path.Combine(AcoustIdFolder.Root(own), "state", "track-updated.bin")), t => t != 0);
        Assert.Contains(IndexRoll.ReadRecords<TrackMetaRecord>(Path.Combine(AcoustIdFolder.Root(own), "state", "track-meta.bin")), r => r.Updated != 0);
        SameIndex(simulation, own, ownIndex, condensed, condensedIndex);
        Assert.True(condensedBytes < jsonBytes, $"{condensedBytes:N0} bytes in music-id's form against {jsonBytes:N0} in AcoustID's");
    }

    [Fact]
    public void A_hard_link_is_the_same_file_and_taking_it_away_leaves_the_file()
    {
        using var work = new WorkFolder();
        var original = Path.Combine(work.Path, "fp-00001.dat");
        File.WriteAllBytes(original, [1, 2, 3, 4]);
        var link = Path.Combine(work.Path, "published", "fp-00001.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Assert.True(HardLink.TryCreate(link, original));
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(link));

        // Published again: the old link gives way to a new one.
        Assert.True(HardLink.TryCreate(link, original));
        Directory.Delete(Path.Combine(work.Path, "published"), recursive: true);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(original));
    }

    sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public static MovingClock On(DateOnly day) => new() { Now = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero) };
    }

    static readonly Fetch.Endpoints MadeUp = new(FakeServer.MusicBrainz, FakeServer.AcoustId, Day1);

    /// <summary>Serves AcoustID's own files of the days written into <paramref name="downloads"/>, listing those
    /// <paramref name="listed"/> lets through in the month's index.json.</summary>
    static void ServeAcoustId(FakeServer server, string downloads, Func<string, bool>? listed = null)
    {
        var month = Path.Combine(downloads, "acoustid", "2011", "2011-08");
        var index = new List<string>();
        foreach (var file in Directory.EnumerateFiles(month, "*-update.jsonl.gz"))
        {
            var name = Path.GetFileName(file);
            server.Files[new Uri(FakeServer.AcoustId, "2011/2011-08/" + name).AbsoluteUri] = File.ReadAllBytes(file);
            if (listed?.Invoke(name) ?? true) index.Add($"{{\"name\":\"{name}\",\"size\":{new FileInfo(file).Length}}}");
        }
        server.Text(new Uri(FakeServer.AcoustId, "2011/2011-08/"), "index.json", "[" + string.Join(",", index) + "]");
    }

    static bool AskedAcoustId(FakeServer server, string day) =>
        server.Requests.Any(request => request.Url.StartsWith(FakeServer.AcoustId.AbsoluteUri, StringComparison.Ordinal) && request.Url.Contains(day, StringComparison.Ordinal));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_started_from_the_published_base_and_AcoustIDs_days_answers_as_one_that_replayed_every_day(bool overHttp)
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new Simulation(41);
        simulation.Write(downloads, 9);
        var cancel = TestContext.Current.CancellationToken;

        // The publisher: replays AcoustID's days and publishes a base through day 7. Published again, nothing changes.
        var publisher = Path.Combine(work.Path, "publisher");
        var published = Path.Combine(work.Path, "published");
        AcoustIdFolder.Build(publisher, downloads, null, cancel, Day1.AddDays(4));
        AcoustIdFolder.Build(publisher, downloads, null, cancel, Day1.AddDays(6));   // a patch: the base rolls it in
        var manifest = AcoustIdPublisher.Publish(publisher, published, null, cancel);
        Assert.Equal(Day1.AddDays(6), manifest.Base!.Through);
        Assert.Empty(manifest.Days);
        Assert.Contains(manifest.Base.Files, f => f.Packed == "br");
        Assert.Equal(manifest.Updated, AcoustIdPublisher.Publish(publisher, published, null, cancel).Updated);
        Assert.True(File.Exists(Path.Combine(published, "acoustid", "NOTICE.txt")));

        // The copy: the base from the folder, or over HTTP; days 8 and 9 from AcoustID.
        var server = new FakeServer();
        ServeAcoustId(server, downloads);
        var source = published;
        if (overHttp)
        {
            source = "https://data.example/music-id/";
            foreach (var file in Directory.EnumerateFiles(published, "*", SearchOption.AllDirectories))
                server.Files[new Uri(new Uri(source), Path.GetRelativePath(published, file).Replace(Path.DirectorySeparatorChar, '/')).AbsoluteUri] = File.ReadAllBytes(file);
        }
        var copy = Path.Combine(work.Path, "copy");
        using var http = server.Client();
        var subscription = new AcoustIdSubscription(copy, source, http, MadeUp, MovingClock.On(Day1.AddDays(9)));
        Assert.True(await subscription.HasWorkAsync(cancel));
        var folder = (await subscription.UpdateAsync(null, cancel))!;
        Assert.True(IsPatch(folder));   // the base's index, patched with the two days
        Assert.False(AskedAcoustId(server, "2011-08-25-"));   // the base's last day
        Assert.False(await subscription.HasWorkAsync(cancel));
        Assert.Equal(folder, await subscription.UpdateAsync(null, cancel));   // nothing new: the same folder
        Assert.False(Directory.EnumerateFiles(Path.Combine(copy, "acoustid-incoming"), "*", SearchOption.AllDirectories).Any());

        // The same tables as the publisher's once it has replayed the same days, but where the copy's own archive keeps
        // the days after the base.
        AcoustIdFolder.Build(publisher, downloads, null, cancel);
        var mine = AcoustIdFolder.Root(publisher);
        var theirs = AcoustIdFolder.Root(copy);
        foreach (var table in new[] { "tracks.bin", "links.bin", "track-tags.bin", "track-meta.bin", "track-updated.bin", "fingerprint-updated.bin", "meta-locations.bin" })
            Assert.True(File.ReadAllBytes(Path.Combine(mine, "state", table)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(theirs, "state", table))), $"{table} differs");
        var a = IndexRoll.ReadRecords<FingerprintState>(Path.Combine(mine, "state", "fingerprints.bin"));
        var b = IndexRoll.ReadRecords<FingerprintState>(Path.Combine(theirs, "state", "fingerprints.bin"));
        for (int i = 0; i < a.Length; i++) Assert.Equal(a[i] with { Location = 0 }, b[i] with { Location = 0 });

        var full = Path.Combine(work.Path, "full");
        var built = AcoustIdFolder.Build(full, downloads, null, cancel)!;
        using var expected = new AcoustIdStore(built, AcoustIdFolder.ArchiveFolder(full));
        using var actual = new AcoustIdStore(folder, AcoustIdFolder.ArchiveFolder(copy));
        Assert.Equal(expected.Manifest.Through, actual.Manifest.Through);
        Assert.True(actual.Manifest.TagsComplete);
        SameAnswers(simulation, expected, actual);
    }

    [Fact]
    public async Task A_copy_takes_each_of_AcoustIDs_days_once_its_over_and_whole()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new Simulation(43);
        simulation.Write(downloads, 10);
        var cancel = TestContext.Current.CancellationToken;

        var publisher = Path.Combine(work.Path, "publisher");
        var published = Path.Combine(work.Path, "published");
        AcoustIdFolder.Build(publisher, downloads, null, cancel, Day1.AddDays(6));
        AcoustIdPublisher.Publish(publisher, published, null, cancel);   // a base through day 7, 2011-08-25

        // Day 8 is still under way: AcoustID isn't asked at all.
        var server = new FakeServer();
        using var http = server.Client();
        var copy = Path.Combine(work.Path, "copy");
        var clock = MovingClock.On(Day1.AddDays(7));
        var subscription = new AcoustIdSubscription(copy, published, http, MadeUp, clock);
        ServeAcoustId(server, downloads);
        await subscription.UpdateAsync(null, cancel);
        Assert.Equal(Day1.AddDays(6), AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(copy))!.Through);
        Assert.False(await subscription.HasWorkAsync(cancel));
        Assert.Empty(server.Requests);

        // Days later: day 8 is whole; day 9 has the four tables it needs but not yet meta and track_meta, with nothing
        // after it, so it may not be whole yet; day 10 isn't there.
        clock.Now = clock.Now.AddDays(4);
        ServeAcoustId(server, downloads, name => name.CompareTo("2011-08-27") < 0 || (name.StartsWith("2011-08-27-", StringComparison.Ordinal) && !name.Contains("meta", StringComparison.Ordinal)));
        Assert.True(await subscription.HasWorkAsync(cancel));
        await subscription.UpdateAsync(null, cancel);
        Assert.Equal(Day1.AddDays(7), AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(copy))!.Through);
        Assert.False(AskedAcoustId(server, "2011-08-27-fingerprint"));
        Assert.False(await subscription.HasWorkAsync(cancel));

        // Then day 9 is whole, and day 10 has only its tracks so far.
        ServeAcoustId(server, downloads, name => name.CompareTo("2011-08-28") < 0 || name.StartsWith("2011-08-28-track-", StringComparison.Ordinal));
        var folder = (await subscription.UpdateAsync(null, cancel))!;
        Assert.Equal(Day1.AddDays(8), AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(copy))!.Through);
        Assert.False(AskedAcoustId(server, "2011-08-28-track-update"));

        // A newer base published later isn't taken: the copy's days already bring it as far.
        AcoustIdFolder.Build(publisher, downloads, null, cancel, Day1.AddDays(8));
        AcoustIdPublisher.Publish(publisher, published, null, cancel);
        Assert.False(await subscription.HasWorkAsync(cancel));
        Assert.Equal(folder, await subscription.UpdateAsync(null, cancel));

        var full = Path.Combine(work.Path, "full");
        var built = AcoustIdFolder.Build(full, downloads, null, cancel, Day1.AddDays(8))!;
        using var expected = new AcoustIdStore(built, AcoustIdFolder.ArchiveFolder(full));
        using var actual = new AcoustIdStore(folder, AcoustIdFolder.ArchiveFolder(copy));
        Assert.Equal(expected.Manifest.Through, actual.Manifest.Through);
        SameAnswers(simulation, expected, actual);
    }

    static bool IsPatch(string folder) => File.Exists(Path.Combine(folder, AcoustIdPatchManifest.FileName));

    static AcoustIdManifest Manifest(string data, string folder)
    {
        using var store = new AcoustIdStore(folder, AcoustIdFolder.ArchiveFolder(data));
        return store.Manifest;
    }

    /// <summary>Every fingerprint the days gave, whole, noisy and cut, finds the same answers in both, with the same
    /// shared term counts for each fingerprint.</summary>
    static void SameAnswers(Simulation simulation, AcoustIdStore expected, AcoustIdStore actual)
    {
        int found = 0, tagged = 0;
        foreach (var (values, length) in simulation.Songs())
            foreach (var query in new[] { values, AcoustIdTests.Noisy(values, length), values[(values.Length / 3)..] })
            {
                var terms = Matching.ExtractQuery(query);
                Assert.Equal(HitsByFingerprint(expected, terms), HitsByFingerprint(actual, terms));
                foreach (var duration in new int?[] { null, length })
                {
                    var want = expected.Search(query, duration);
                    var got = actual.Search(query, duration);
                    Assert.Equal(want.Count, got.Count);
                    for (int i = 0; i < want.Count; i++)
                    {
                        Assert.Equal(want[i].Score, got[i].Score);
                        Assert.Equal(want[i].AcoustId, got[i].AcoustId);
                        Assert.Equal(want[i].FingerprintId, got[i].FingerprintId);
                        Assert.Equal(want[i].Recordings, got[i].Recordings);
                        Assert.Equal(want[i].Submitted, got[i].Submitted);
                        if (want[i].Submitted is not null) tagged++;
                    }
                    found += want.Count;
                }
            }
        Assert.True(found > 0, "the queries should find something");
        Assert.True(tagged > 0, "some AcoustIDs without recordings should have submitted tags");
    }

    static SortedDictionary<int, int> HitsByFingerprint(AcoustIdStore store, uint[] terms)
    {
        var hits = new Dictionary<int, int>();
        store.CountHits(terms, hits);
        var byId = new SortedDictionary<int, int>();
        foreach (var (doc, count) in hits) byId.Add(store.FingerprintId(doc), count);
        return byId;
    }

    /// <summary>
    /// Made-up AcoustID days with what real ones have: new tracks, fingerprints and links every day; merges, also of
    /// tracks merged into before; fingerprints sent again, changed, or moved to another track; links counted again,
    /// disabled and enabled again; and rows naming a track whose own row comes a day or two later.
    /// </summary>
    internal sealed class Simulation(int seed)
    {
        readonly Random random = new(seed);
        readonly List<int> seen = [];
        readonly Dictionary<int, int> mergedInto = [];
        readonly Dictionary<int, int> mergedOn = [];
        readonly Dictionary<int, int> attached = [];
        readonly Dictionary<int, (uint[] Values, int Length)> fingerprints = [];
        readonly Dictionary<(int Track, Guid Mbid), (int Count, bool Disabled)> links = [];
        readonly Dictionary<int, List<string>> later = [];
        readonly Dictionary<(int Day, string Table), List<string>> rows = [];
        readonly Dictionary<(int Track, int Meta), int> tagged = [];
        int nextTrack = 1, nextFingerprint = 1, nextSong = 1, nextMeta = 1, days;

        /// <summary>Whether some days undo a merge, which a patch can't follow.</summary>
        public bool Unmerges { get; init; }

        /// <summary>The track whose merge was undone, if any.</summary>
        public int Undone { get; private set; }

        static readonly Guid[] Recordings = Enumerable.Range(1, 9).Select(n => Guid.Parse($"bbbbbbbb-0000-4000-8000-{n:D12}")).ToArray();

        static Guid Gid(int track) => Guid.Parse($"aaaaaaaa-0000-4000-8000-{track:D12}");

        public IEnumerable<(uint[] Values, int Length)> Songs() => fingerprints.Values;

        void Row(int day, string table, string json)
        {
            if (!rows.TryGetValue((day, table), out var list)) rows[(day, table)] = list = [];
            list.Add(json);
        }

        // A merge updates the row, as AcoustID's do now and then.
        string TrackRow(int id, int newId) =>
            $"{{\"id\":{id},\"gid\":\"{Gid(id)}\"{(newId != 0 ? $",\"new_id\":{newId},\"updated\":\"2011-09-0{1 + id % 9}T10:00:00.25+00:00\"" : "")},\"created\":\"2011-08-19T10:00:00+00:00\"}}";

        int Root(int t)
        {
            for (int hops = 0; hops < 100 && mergedInto.TryGetValue(t, out var next); hops++) t = next;
            return t;
        }

        int AnyTrack() => seen[random.Next(seen.Count)];

        void Day(int day)
        {
            if (later.Remove(day, out var waiting)) foreach (var json in waiting) Row(day, "track", json);

            // New tracks, one of them only named today and given its row a day or two later.
            for (int i = random.Next(2, 5); i > 0; i--)
            {
                int id = nextTrack++;
                seen.Add(id);
                Row(day, "track", TrackRow(id, 0));
            }
            int pending = nextTrack++;
            int comes = day + 1 + random.Next(2);
            if (!later.TryGetValue(comes, out var list)) later[comes] = list = [];
            list.Add(TrackRow(pending, 0));

            // New fingerprints, some sent again later or changed, some moved to another track.
            for (int i = random.Next(3, 7); i > 0; i--)
            {
                int id = nextFingerprint++;
                var song = (AcoustIdTests.Song(seed * 1000 + nextSong++, 300 + random.Next(600)), 120 + random.Next(200));
                fingerprints[id] = song;
                Row(day, "fingerprint", FingerprintRow(id, song));
                int track = random.Next(8) == 0 ? pending : AnyTrack();
                attached[id] = track;
                Row(day, "track_fingerprint", $"{{\"track_id\":{track},\"fingerprint_id\":{id},\"submission_count\":1,\"created\":\"2011-08-19T10:00:00+00:00\"}}");
                if (random.Next(3) != 0) Tag(day, track);
            }
            // Tags sent again for an AcoustID, so a set can overtake its best.
            if (tagged.Count > 0 && random.Next(2) == 0)
            {
                var (again, sent) = tagged.Keys.ElementAt(random.Next(tagged.Count));
                Tag(day, again, random.Next(2) == 0 ? sent : null);
            }
            if (day > 1 && random.Next(2) == 0)
            {
                int id = random.Next(1, nextFingerprint);
                if (random.Next(2) == 0) fingerprints[id] = (AcoustIdTests.Song(seed * 1000 + nextSong++, 400), fingerprints[id].Length);
                Row(day, "fingerprint", FingerprintRow(id, fingerprints[id]));
            }
            if (day > 1 && random.Next(2) == 0)
            {
                int id = random.Next(1, nextFingerprint), track = AnyTrack();
                attached[id] = track;
                Row(day, "track_fingerprint", $"{{\"track_id\":{track},\"fingerprint_id\":{id},\"submission_count\":2,\"created\":\"2011-08-19T10:00:00+00:00\",\"updated\":\"2011-08-2{day % 10}T10:00:00+00:00\"}}");
            }

            // Merges of one root into another: now and then into a track merged into before, so chains form.
            if (day > 1)
                for (int i = random.Next(3); i > 0; i--)
                {
                    int from = AnyTrack(), into = AnyTrack();
                    if (mergedInto.ContainsKey(from) || Root(into) == from) continue;
                    mergedInto[from] = into;
                    mergedOn[from] = day;
                    Row(day, "track", TrackRow(from, into));
                }
            // Undone: a merge of the first days, of a track with a fingerprint of its own.
            if (Unmerges && day == 6 && mergedInto.Keys.FirstOrDefault(t => mergedOn[t] <= 3 && attached.ContainsValue(t)) is var undone and > 0)
            {
                mergedInto.Remove(undone);
                Undone = undone;
                Row(day, "track", TrackRow(undone, 0));
            }

            // Links: new ones (also on merged tracks and on the track not given its row yet), counted again, disabled,
            // enabled again.
            for (int i = random.Next(1, 5); i > 0; i--)
            {
                int track = random.Next(10) == 0 ? pending : AnyTrack();
                var key = (track, Recordings[random.Next(Recordings.Length)]);
                links[key] = (links.TryGetValue(key, out var was) ? was.Count + 1 : 1 + random.Next(3), false);
                Row(day, "track_mbid", LinkRow(key));
            }
            if (links.Count > 0 && random.Next(2) == 0)
            {
                var key = links.Keys.ElementAt(random.Next(links.Count));
                links[key] = (links[key].Count, !links[key].Disabled);
                Row(day, "track_mbid", LinkRow(key));
            }
        }

        /// <summary>Tags sent with a fingerprint of <paramref name="track"/>: a new set, or one sent before (AcoustID keeps
        /// each set once), counted once more for the track.</summary>
        void Tag(int day, int track, int? same = null)
        {
            int meta;
            if (same is { } m) meta = m;
            else if (nextMeta > 1 && random.Next(3) == 0) meta = random.Next(1, nextMeta);
            else
            {
                meta = nextMeta++;
                var year = random.Next(3) == 0 ? "" : $",\"year\":{1960 + meta % 60}";
                var disc = random.Next(4) == 0 ? ",\"disc_no\":2" : "";
                Row(day, "meta", $"{{\"id\":{meta},\"track\":\"Title {meta} \u00e9\",\"artist\":\"Artist {meta % 7}\",\"album\":\"Album {meta % 5}\",\"track_no\":{meta % 12 + 1}{disc}{year},\"created\":\"2011-08-19T10:00:00+00:00\"}}");
            }
            int count = tagged[(track, meta)] = tagged.GetValueOrDefault((track, meta)) + 1;
            Row(day, "track_meta", $"{{\"track_id\":{track},\"meta_id\":{meta},\"submission_count\":{count},\"created\":\"2011-08-19T10:00:00+00:00\"{(count > 1 ? $",\"updated\":\"2011-08-2{day % 10}T11:00:00+00:00\"" : "")}}}");
        }

        static string FingerprintRow(int id, (uint[] Values, int Length) song) =>
            $"{{\"id\":{id},\"fingerprint\":[{string.Join(",", song.Values.Select(v => unchecked((int)v)))}],\"length\":{song.Length},\"created\":\"2011-08-19T10:00:00+00:00\"}}";

        string LinkRow((int Track, Guid Mbid) key)
        {
            var (count, disabled) = links[key];
            return $"{{\"track_id\":{key.Track},\"mbid\":\"{key.Mbid}\",\"submission_count\":{count}{(disabled ? ",\"disabled\":true" : "")},\"created\":\"2011-08-19T10:00:00+00:00\"}}";
        }

        /// <summary>Writes the days up to <paramref name="through"/>, making those not made yet.</summary>
        public void Write(string downloads, int through)
        {
            for (; days < through; days++) Day(days + 1);
            for (int day = 1; day <= through; day++)
            {
                var date = Day1.AddDays(day - 1);
                var folder = Path.Combine(downloads, "acoustid", $"{date:yyyy}", $"{date:yyyy-MM}");
                Directory.CreateDirectory(folder);
                foreach (var table in new[] { "track", "fingerprint", "track_fingerprint", "track_mbid", "meta", "track_meta", "track_puid" })
                {
                    var path = Path.Combine(folder, $"{date:yyyy-MM-dd}-{table}-update.jsonl.gz");
                    if (File.Exists(path)) continue;
                    using var gzip = new GZipStream(File.Create(path), CompressionLevel.Fastest);
                    var text = rows.TryGetValue((day, table), out var list) ? string.Join("\n", list) + "\n" : "";
                    gzip.Write(Encoding.UTF8.GetBytes(text));
                }
            }
        }
    }
}
