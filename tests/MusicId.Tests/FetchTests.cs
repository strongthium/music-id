using System.IO.Compression;
using System.Text;
using Strongthium.MusicId.Fetch;

namespace Strongthium.MusicId.Tests;

public sealed class FetchTests
{
    private static readonly Endpoints Made = new(FakeServer.MusicBrainz, FakeServer.AcoustId, new DateOnly(2026, 11, 29));
    private static readonly FixedClock Clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    /// <summary>An export with the three files music-id uses, and AcoustID from 2026-11-29 to 2026-12-01, with a day
    /// before the first and a table music-id doesn't use, which are left out.</summary>
    private static FakeServer Server(string export = "20261205-002220", string? wrongSumFor = null)
    {
        var server = new FakeServer();
        server.Export(export, new Dictionary<string, byte[]>
        {
            ["mbdump"] = FakeServer.Noise(300_000, 1),
            ["mbdump-derived"] = FakeServer.Noise(40_000, 2),
            ["mbdump-cover-art-archive"] = FakeServer.Noise(9_000, 3),
            ["mbdump-edit"] = FakeServer.Noise(1_000, 4),
        }, wrongSumFor);
        var tables = new[] { "fingerprint", "track", "track_fingerprint", "track_mbid", "meta", "track_meta", "track_puid" };
        server.Month(2026, 11, new[] { 28, 29, 30 }.SelectMany(day => tables.Select(table => (new DateOnly(2026, 11, day), table, table == "fingerprint" ? 3000 : 40))));
        server.Month(2026, 12, tables.Select(table => (new DateOnly(2026, 12, 1), table, table == "fingerprint" ? 3000 : 40)));
        return server;
    }

    private static FetchOptions Options(WorkFolder folder) => new() { DataFolder = folder.Path };

    private static Fetcher NewFetcher(HttpClient http, FetchOptions options, Catalog catalog) => new(http, options, catalog)
    {
        WaitBeforeTry = _ => TimeSpan.Zero,
        SpareSpace = 0,
    };

    private static Task<Catalog> ReadAsync(FakeServer server, FetchOptions options) =>
        new CatalogReader(server.Client(), Made, Clock).ReadAsync(options, null, TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheCatalogHasTheChosenFilesInOrder()
    {
        using var folder = new WorkFolder();
        var catalog = await ReadAsync(Server(), Options(folder));

        Assert.Equal("20261205-002220", catalog.Export);
        Assert.Equal(new DateOnly(2026, 12, 1), catalog.AcoustIdThrough);
        Assert.Equal(["mbdump.tar.bz2", "mbdump-derived.tar.bz2", "mbdump-cover-art-archive.tar.bz2"],
            catalog.Files.Where(file => file.Source == Source.MusicBrainz).Select(file => file.Name));
        Assert.All(catalog.Files.Where(file => file.Source == Source.MusicBrainz), file => Assert.NotNull(file.Sha256));
        Assert.Equal(300_000, catalog.Files[0].Size);
        Assert.Equal("musicbrainz/20261205-002220/mbdump.tar.bz2", catalog.Files[0].Path);

        var acoustId = catalog.Files.Where(file => file.Source == Source.AcoustId).ToList();
        Assert.Equal(3 * 6, acoustId.Count);
        Assert.Equal("acoustid/2026/2026-11/2026-11-29-fingerprint-update.jsonl.gz", acoustId[0].Path);
        Assert.Equal(["fingerprint", "track", "track_fingerprint", "track_mbid", "meta", "track_meta"], acoustId.Take(6).Select(file => file.Part));
        Assert.DoesNotContain(acoustId, file => file.Part == "track_puid" || file.Day < new DateOnly(2026, 11, 29));
        Assert.Equal(acoustId.OrderBy(file => file.Day).Select(file => file.Day), acoustId.Select(file => file.Day));
    }

    [Fact]
    public async Task AMonthLongOverIsReadFromTheFolderTheSecondTime()
    {
        using var folder = new WorkFolder();
        var server = Server();
        await ReadAsync(server, Options(folder));
        var november = new Uri(FakeServer.AcoustId, "2026/2026-11/index.json").AbsoluteUri;
        var december = new Uri(FakeServer.AcoustId, "2026/2026-12/index.json").AbsoluteUri;
        Assert.Equal(1, server.Gets(november));

        var again = await ReadAsync(server, Options(folder));
        Assert.Equal(1, server.Gets(november));
        Assert.Equal(2, server.Gets(december));
        Assert.Equal(3 * 6 + 3, again.Files.Count);
    }

    [Fact]
    public async Task AMonthTheServerDoesntHaveIsLeftOut()
    {
        using var folder = new WorkFolder();
        var server = Server();
        server.Files.TryRemove(new Uri(FakeServer.AcoustId, "2026/2026-12/index.json").AbsoluteUri, out _);
        var catalog = await ReadAsync(server, Options(folder));
        Assert.Equal(new DateOnly(2026, 11, 30), catalog.AcoustIdThrough);
    }

    [Fact]
    public async Task ChoosingNothingFromASourceAsksItNothing()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        options.MusicBrainz = [];
        options.AcoustId = ["track_mbid"];
        var catalog = await ReadAsync(server, options);
        Assert.Null(catalog.Export);
        Assert.All(catalog.Files, file => Assert.Equal("track_mbid", file.Part));
        Assert.DoesNotContain(server.Requests, request => request.Url.StartsWith(FakeServer.MusicBrainz.AbsoluteUri, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryFileIsDownloadedCheckedAndCountedOnce()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var fetcher = NewFetcher(server.Client(), options, catalog);
        var seen = new List<FileVerified>();
        fetcher.Verified += seen.Add;

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Null(result.Problem);
        Assert.Empty(result.Failed);
        Assert.Equal(catalog.Files.Count, result.Verified);
        Assert.Equal(Enumerable.Range(1, catalog.Files.Count), seen.Select(done => done.Verified));
        Assert.Equal(catalog.KnownBytes, seen[^1].VerifiedBytes);
        foreach (var file in catalog.Files)
        {
            Assert.Equal(server.Files[file.Url.AbsoluteUri], File.ReadAllBytes(fetcher.LocalPath(file)));
            Assert.False(File.Exists(fetcher.LocalPath(file) + ".part"));
        }
        Assert.Equal(FetchPhase.Finished, fetcher.Status().Phase);
    }

    [Fact]
    public async Task ADroppedDownloadContinuesWhereItStopped()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var mbdump = catalog.Files[0];
        server.CutShort[mbdump.Url.AbsoluteUri] = 2;
        var fetcher = NewFetcher(server.Client(), options, catalog);
        var notes = new List<string>();
        fetcher.Note += notes.Add;

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Empty(result.Failed);
        var tries = server.Requests.Where(request => request.Method == "GET" && request.Url == mbdump.Url.AbsoluteUri).ToList();
        Assert.Equal(3, tries.Count);
        Assert.Null(tries[0].From);
        Assert.True(tries[1].From > 0, "The second try asks for the rest only.");
        Assert.True(tries[2].From > tries[1].From);
        Assert.Equal(server.Files[mbdump.Url.AbsoluteUri], File.ReadAllBytes(fetcher.LocalPath(mbdump)));
        Assert.Equal(2, notes.Count(note => note.Contains("Trying again", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AServerThatIgnoresRangeStillGivesTheRightFile()
    {
        using var folder = new WorkFolder();
        var server = Server();
        server.IgnoreRange = true;
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var mbdump = catalog.Files[0];
        server.CutShort[mbdump.Url.AbsoluteUri] = 1;
        var fetcher = NewFetcher(server.Client(), options, catalog);

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Empty(result.Failed);
        Assert.Equal(server.Files[mbdump.Url.AbsoluteUri], File.ReadAllBytes(fetcher.LocalPath(mbdump)));
    }

    [Fact]
    public async Task APartLeftByAnEarlierRunIsContinued()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        options.AcoustId = [];
        var catalog = await ReadAsync(server, options);
        var mbdump = catalog.Files[0];
        var fetcher = NewFetcher(server.Client(), options, catalog);
        var local = fetcher.LocalPath(mbdump);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllBytes(local + ".part", server.Files[mbdump.Url.AbsoluteUri][..100_000]);

        await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(100_000, server.Requests.Single(request => request.Method == "GET" && request.Url == mbdump.Url.AbsoluteUri).From);
        Assert.Equal(server.Files[mbdump.Url.AbsoluteUri], File.ReadAllBytes(local));
    }

    [Fact]
    public async Task AFileThatNeverMatchesItsChecksumIsGivenUpAndNotKept()
    {
        using var folder = new WorkFolder();
        var server = Server(wrongSumFor: "mbdump-derived");
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var derived = catalog.Files.Single(file => file.Part == "mbdump-derived");
        var fetcher = NewFetcher(server.Client(), options, catalog);

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        var (file, reason) = Assert.Single(result.Failed);
        Assert.Equal(derived, file);
        Assert.Contains("SHA-256", reason, StringComparison.Ordinal);
        Assert.Equal(fetcher.Downloads, server.Gets(derived.Url.AbsoluteUri));
        Assert.False(File.Exists(fetcher.LocalPath(derived)));
        Assert.False(File.Exists(fetcher.LocalPath(derived) + ".part"));
        Assert.Equal(catalog.Files.Count - 1, result.Verified);
    }

    [Fact]
    public async Task ADamagedGzipIsDownloadedAgain()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        options.MusicBrainz = [];
        var catalog = await ReadAsync(server, options);
        var fingerprint = catalog.Files[0];
        server.Damage[fingerprint.Url.AbsoluteUri] = 1;
        var fetcher = NewFetcher(server.Client(), options, catalog);
        var notes = new List<string>();
        fetcher.Note += notes.Add;

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Empty(result.Failed);
        Assert.Equal(2, server.Gets(fingerprint.Url.AbsoluteUri));
        Assert.Contains(notes, note => note.Contains("failed its check", StringComparison.Ordinal));
        Assert.Equal(server.Files[fingerprint.Url.AbsoluteUri], File.ReadAllBytes(fetcher.LocalPath(fingerprint)));
    }

    [Fact]
    public async Task AFileTheServerDoesntHaveFailsWithoutRetrying()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var gone = catalog.Files[^1];
        server.Files.TryRemove(gone.Url.AbsoluteUri, out _);
        var fetcher = NewFetcher(server.Client(), options, catalog);

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(gone, Assert.Single(result.Failed).File);
        Assert.Equal(1, server.Gets(gone.Url.AbsoluteUri));
    }

    [Fact]
    public async Task FilesAlreadyHereAreNotDownloadedAgain()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        await NewFetcher(server.Client(), options, catalog).RunAsync(TestContext.Current.CancellationToken);
        var before = server.Requests.Count;

        var again = NewFetcher(server.Client(), options, catalog);
        var raised = 0;
        again.Verified += _ => raised++;
        var result = await again.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(before, server.Requests.Count);
        Assert.Equal(catalog.Files.Count, result.AlreadyHad);
        Assert.Equal(catalog.Files.Count, result.Verified);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task RecheckReadsEveryFileAgainAndReplacesADamagedOne()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var first = NewFetcher(server.Client(), options, catalog);
        await first.RunAsync(TestContext.Current.CancellationToken);
        var track = catalog.Files.First(file => file.Part == "track");
        var local = first.LocalPath(track);
        var bytes = File.ReadAllBytes(local);
        bytes[bytes.Length / 2] ^= 0x33;
        File.WriteAllBytes(local, bytes);

        options.Recheck = true;
        var again = NewFetcher(server.Client(), options, catalog);
        var rechecked = new List<FileVerified>();
        again.Verified += rechecked.Add;
        var result = await again.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(catalog.Files.Count, rechecked.Count);
        Assert.All(rechecked, done => Assert.True(done.Rechecked));
        Assert.Equal(2, server.Gets(track.Url.AbsoluteUri));
        Assert.Equal(server.Files[track.Url.AbsoluteUri], File.ReadAllBytes(local));
        Assert.Empty(result.Failed);
    }

    [Fact]
    public async Task AFileOfTheWrongSizeIsDownloadedAgain()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var fetcher = NewFetcher(server.Client(), options, catalog);
        var file = catalog.Files[1];
        Directory.CreateDirectory(Path.GetDirectoryName(fetcher.LocalPath(file))!);
        File.WriteAllBytes(fetcher.LocalPath(file), [1, 2, 3]);

        await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(server.Files[file.Url.AbsoluteUri], File.ReadAllBytes(fetcher.LocalPath(file)));
    }

    [Fact]
    public async Task ANewExportReplacesTheOldOneOnlyOnceItsComplete()
    {
        using var folder = new WorkFolder();
        var options = Options(folder);
        options.AcoustId = [];
        var old = Server("20261202-002233");
        var oldCatalog = await ReadAsync(old, options);
        await NewFetcher(old.Client(), options, oldCatalog).RunAsync(TestContext.Current.CancellationToken);
        var oldFolder = Path.Combine(folder.Path, "musicbrainz", "20261202-002233");
        Assert.True(Directory.Exists(oldFolder));

        // The new export fails one file: the old one stays.
        var broken = Server("20261205-002220", wrongSumFor: "mbdump");
        var brokenResult = await NewFetcher(broken.Client(), options, await ReadAsync(broken, options)).RunAsync(TestContext.Current.CancellationToken);
        Assert.Single(brokenResult.Failed);
        Assert.Empty(brokenResult.RemovedExports);
        Assert.True(Directory.Exists(oldFolder));

        // Complete: the old one goes, and anything that isn't an export's folder stays.
        Directory.CreateDirectory(Path.Combine(folder.Path, "musicbrainz", "mine"));
        var fixedServer = Server("20261205-002220");
        var result = await NewFetcher(fixedServer.Client(), options, await ReadAsync(fixedServer, options)).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["20261202-002233"], result.RemovedExports);
        Assert.False(Directory.Exists(oldFolder));
        Assert.True(Directory.Exists(Path.Combine(folder.Path, "musicbrainz", "mine")));
        Assert.True(File.Exists(Path.Combine(folder.Path, "musicbrainz", "20261205-002220", "mbdump.tar.bz2")));
    }

    [Fact]
    public async Task NotEnoughSpaceStopsBeforeDownloadingAnything()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        var before = server.Requests.Count;
        var fetcher = new Fetcher(server.Client(), options, catalog) { SpareSpace = long.MaxValue / 2 };

        var result = await fetcher.RunAsync(TestContext.Current.CancellationToken);

        Assert.Contains("needs", result.Problem, StringComparison.Ordinal);
        Assert.Equal(before, server.Requests.Count);
        Assert.Equal(FetchPhase.Failed, fetcher.Status().Phase);
    }

    [Fact]
    public async Task OnlyOneCopyDownloadsIntoAFolder()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        var catalog = await ReadAsync(server, options);
        using var other = new FileStream(Path.Combine(folder.Path, ".music-id-fetch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var result = await NewFetcher(server.Client(), options, catalog).RunAsync(TestContext.Current.CancellationToken);

        Assert.Contains("Another copy", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoppingKeepsThePartForNextTime()
    {
        using var folder = new WorkFolder();
        var server = Server();
        var options = Options(folder);
        options.AcoustId = [];
        options.Connections = 1;
        var catalog = await ReadAsync(server, options);
        var mbdump = catalog.Files[0];
        using var stop = new CancellationTokenSource();
        // The first try is cut short, and the run is stopped while it waits to try again.
        server.CutShort[mbdump.Url.AbsoluteUri] = 1;
        var fetcher = new Fetcher(server.Client(), options, catalog) { WaitBeforeTry = _ => TimeSpan.FromMinutes(5), SpareSpace = 0 };
        fetcher.Note += _ => stop.Cancel();

        var result = await fetcher.RunAsync(stop.Token);

        Assert.True(result.Stopped);
        Assert.Null(result.Problem);
        Assert.False(File.Exists(fetcher.LocalPath(mbdump)));
        Assert.True(new FileInfo(fetcher.LocalPath(mbdump) + ".part").Length > 0);
        Assert.Equal(FetchPhase.Stopped, fetcher.Status().Phase);
    }

    [Fact]
    public void TheGzipCheckFindsDamageAndAFileCutShort()
    {
        using var folder = new WorkFolder();
        var good = FakeServer.Gzip(Enumerable.Range(0, 5000).Select(line => $"{{\"id\":{line},\"fingerprint\":[{line},{line * 7},{-line}]}}"));
        string? Check(byte[] bytes)
        {
            var path = Path.Combine(folder.Path, Guid.NewGuid().ToString("N") + ".gz");
            File.WriteAllBytes(path, bytes);
            return Fetcher.CheckGzip(path, null, CancellationToken.None);
        }

        Assert.Null(Check(good));
        // An empty file as AcoustID publishes it: a gzip header, an empty block and a trailer, 20 bytes.
        Assert.Null(Check(Convert.FromHexString("1F8B0800000000000003" + "0300" + "0000000000000000")));
        var crc = (byte[])good.Clone();
        crc[^8] ^= 1;
        Assert.NotNull(Check(crc));
        var middle = (byte[])good.Clone();
        middle[middle.Length / 2] ^= 0x10;
        Assert.NotNull(Check(middle));
        Assert.Contains("cut short", Check(good[..(good.Length * 2 / 3)]), StringComparison.Ordinal);
        Assert.NotNull(Check(good[..^4]));
        Assert.NotNull(Check(Encoding.UTF8.GetBytes("not gzip at all, but long enough")));
    }

    [Fact]
    public void Crc32IsGzips()
    {
        Assert.Equal(0xCBF43926u, Crc32.Of("123456789"u8));
        Assert.Equal(0u, Crc32.Of([]));
        var bytes = FakeServer.Noise(10_007, 9);
        var whole = Crc32.Of(bytes);
        var inParts = new Crc32();
        inParts.Append(bytes.AsSpan(0, 13));
        inParts.Append(bytes.AsSpan(13, 4000));
        inParts.Append(bytes.AsSpan(4013));
        Assert.Equal(whole, inParts.Value);

        // The value gzip writes in its own trailer.
        var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
        Assert.Equal(whole, BitConverter.ToUInt32(memory.ToArray().AsSpan(memory.ToArray().Length - 8, 4)));
    }

    [Fact]
    public void ChecksumListsAndIndexesAreRead()
    {
        var sums = CatalogReader.ParseSums($"{new string('a', 64)} *mbdump.tar.bz2\n{new string('B', 64)}  other.tar.bz2\nnot a line\n");
        Assert.Equal(new string('a', 64), sums["mbdump.tar.bz2"]);
        Assert.Equal(new string('b', 64), sums["other.tar.bz2"]);
        Assert.Equal(2, sums.Count);

        var index = CatalogReader.ParseIndex("""[{"name":"2026-12/"},{"name":"2026-12-01-track-update.jsonl.gz","size":721249}]""");
        Assert.Equal([("2026-12-01-track-update.jsonl.gz", 721249L)], index);
        Assert.Throws<InvalidDataException>(() => CatalogReader.ParseIndex("<html>"));
    }

    [Fact]
    public void SizesReadLikeADownloadSite()
    {
        Assert.Equal("1 byte", Sizes.Format(1));
        Assert.Equal("999 bytes", Sizes.Format(999));
        Assert.Equal("1.00 KB", Sizes.Format(1000));
        Assert.Equal("345 KB", Sizes.Format(345_262));
        Assert.Equal("52.8 MB", Sizes.Format(52_834_908));
        Assert.Equal("7.81 GB", Sizes.Format(7_813_886_183));
        Assert.Equal("421 GB", Sizes.Format(421_400_000_000));
        Assert.Equal("7 h 20 min", Sizes.Duration(TimeSpan.FromMinutes(440)));
        Assert.Equal("under a minute", Sizes.Duration(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void OptionsSayWhatsWrong()
    {
        Assert.Null(new FetchOptions { DataFolder = Path.GetFullPath("data") }.Problem());
        Assert.NotNull(new FetchOptions { DataFolder = "relative" }.Problem());
        Assert.NotNull(new FetchOptions { DataFolder = Path.GetFullPath("data"), MusicBrainz = [], AcoustId = [] }.Problem());
        Assert.NotNull(new FetchOptions { DataFolder = Path.GetFullPath("data"), AcoustId = ["fingerprints"] }.Problem());
        Assert.NotNull(new FetchOptions { DataFolder = Path.GetFullPath("data"), Connections = 9 }.Problem());
    }
}
