using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.Tests;

/// <summary>Building music-id's MusicBrainz files from the made-up export, and the recordings and releases they give.</summary>
public sealed class MusicBrainzTests
{
    private static readonly Guid SongOne = Guid.Parse("11111111-0000-4000-8000-000000005000");
    private static readonly Guid SongTwo = Guid.Parse("11111111-0000-4000-8000-000000005001");
    private static readonly Guid MergedSong = Guid.Parse("11111111-0000-4000-8000-00000000dead");
    private static readonly Guid FirstAlbum = Guid.Parse("22222222-0000-4000-8000-000000000100");
    private static readonly Guid BestOf = Guid.Parse("22222222-0000-4000-8000-000000000101");
    private static readonly Guid Bootleg = Guid.Parse("22222222-0000-4000-8000-000000000102");
    private static readonly Guid MergedAlbum = Guid.Parse("22222222-0000-4000-8000-00000000beef");

    [Fact]
    public void Builds_what_the_export_holds()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));

        var manifest = store.Manifest;
        Assert.Equal(FakeDump.Export, manifest.Export);
        Assert.Equal(31, manifest.Schema);
        Assert.Equal("2026-12-05 00:22:21.855108+00", manifest.Timestamp);
        Assert.Equal(2, manifest.Recordings);
        Assert.Equal(3, manifest.Releases);
        Assert.Equal(5, manifest.Tracks);
        Assert.True(manifest.Genres);
        Assert.Equal(["", "official", "bootleg"], manifest.Statuses);
        Assert.Equal(["", "GB", "US"], manifest.Countries);
        Assert.Equal(["", "pop", "rock"], manifest.GenreNames);
        Assert.Equal(["", "eng", "deu"], manifest.Languages); // a language with no ISO code is left out
        Assert.Equal(["", "Latn", "Jpan"], manifest.Scripts);
    }

    [Fact]
    public void Finds_recordings_and_releases_by_MBID_and_by_merged_MBID()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        Assert.Equal(store.FindRecording(SongOne), store.FindRecording(MergedSong));
        Assert.True(store.FindRecording(SongOne) >= 0);
        Assert.Equal(store.FindRelease(FirstAlbum), store.FindRelease(MergedAlbum));
        Assert.Equal(-1, store.FindRecording(Guid.Parse("99999999-0000-4000-8000-000000000000")));
        Assert.Equal(-1, store.FindRelease(SongOne));
    }

    [Fact]
    public void A_recording_has_its_artists_genres_and_releases_most_likely_first()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        var answer = Answers.ForRecording(store, store.FindRecording(SongOne), genres: true, covers: true, releases: 10);

        Assert.Equal(SongOne.ToString(), answer.Recording.Mbid);
        Assert.Equal("Song One", answer.Recording.Title);
        Assert.Equal(215000, answer.Recording.Length);
        Assert.Equal([new Answers.Artist("aaaaaaaa-0000-4000-8000-000000000001", "Ada Band", "", "Ada Band")], answer.Recording.Artists!);
        // Its ISRCs, but not one for a recording that isn't in the export.
        Assert.Equal(["GBAAA9700001", "USAAA0500001"], answer.Recording.Isrcs!);
        // Votes for pop and rock, most first; "favourite" is a tag that isn't a genre.
        Assert.Equal([new Answers.Genre("pop", 5), new Answers.Genre("rock", 3)], answer.Recording.Genres!);

        // Official before bootleg, and the album before the compilation.
        Assert.Equal([FirstAlbum.ToString(), BestOf.ToString(), Bootleg.ToString()], answer.Releases.Select(release => release.Mbid));
        var album = answer.Releases[0];
        Assert.Equal("First Album", album.Title);
        Assert.Equal("1997-05-21", album.Date);
        Assert.Equal("GB", album.Country);
        Assert.Equal("official", album.Status);
        Assert.Equal("eng", album.Language);
        Assert.Equal("Latn", album.Script);
        Assert.Equal(new Answers.Group("33333333-0000-4000-8000-000000000010", "album", null, "1997"), album.Group);
        Assert.Equal("Made-Up Records", album.Label);
        Assert.Equal("MU-001", album.Catalog);
        Assert.Equal("0123456789012", album.Barcode);
        Assert.Equal(new Answers.Medium(1, 2, "CD", 2), album.Medium);
        Assert.Equal("77777777-0000-4000-8000-000000009001", album.Track!.Mbid);
        Assert.Equal((1, "1", "Song One", 214000L), (album.Track.Position, album.Track.Number, album.Track.Title, album.Track.Length!.Value));
        Assert.Equal(answer.Recording.Artists, album.Track.Artists!);
        // A front cover, with the Archive's smaller sizes.
        var cover = $"https://coverartarchive.org/release/{FirstAlbum}/front";
        Assert.Equal(new Answers.Cover(true, cover, new Answers.Thumbnails(cover + "-250", cover + "-500", cover + "-1200")), album.Cover);
        Assert.Equal([new Answers.Genre("rock", 12)], album.Genres!);
        Assert.Null(album.Media);

        var compilation = answer.Releases[1];
        Assert.Equal(["compilation"], compilation.Group!.Secondary!);
        Assert.Equal("2005", compilation.Date);
        Assert.Equal("US", compilation.Country);
        Assert.Equal("deu", compilation.Language);
        Assert.Null(compilation.Catalog); // [none]
        Assert.Null(compilation.Label);
        Assert.Null(compilation.Barcode);
        Assert.Equal("Digital Media", compilation.Medium!.Format);
        // Only a back cover, and none in its release group.
        Assert.Equal(new Answers.Cover(false, $"https://coverartarchive.org/release/{BestOf}/front"), compilation.Cover);

        var bootleg = answer.Releases[2];
        Assert.Equal("1999", bootleg.Date);
        Assert.Null(bootleg.Country);
        Assert.Null(bootleg.Barcode); // an empty barcode
        // No images of its own, but its release group has a front cover.
        Assert.Equal(new Answers.Cover(false, $"https://coverartarchive.org/release/{Bootleg}/front",
            GroupUrl: "https://coverartarchive.org/release-group/33333333-0000-4000-8000-000000000010/front"), bootleg.Cover);
        Assert.Equal("CC-BY-NC-SA-3.0", answer.Licenses.Cover);
        Assert.Null(bootleg.Medium!.Format);
        Assert.Equal("A1", bootleg.Track!.Number);
        Assert.Null(bootleg.Language);
        Assert.Null(bootleg.Script);
        // The live track is credited to both artists, though its recording is credited to the band alone.
        Assert.Equal(["Ada Band", "Bea Singer"], bootleg.Track.Artists!.Select(artist => artist.Name));

        Assert.Equal(new Answers.Licenses("CC0-1.0", "CC-BY-NC-SA-3.0", Cover: "CC-BY-NC-SA-3.0"), answer.Licenses);
    }

    [Fact]
    public void Credits_escapes_and_missing_lengths_come_through()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        var song = Answers.RecordingOf(store, store.FindRecording(SongTwo), genres: true);
        Assert.Equal("Song Two\twith a tab", song.Title);
        Assert.Null(song.Length);
        Assert.Null(song.Genres); // its only tag has a negative count
        Assert.Equal(
            [new Answers.Artist("aaaaaaaa-0000-4000-8000-000000000001", "Ada Band", " feat. ", "Ada Band"), new Answers.Artist("aaaaaaaa-0000-4000-8000-000000000002", "Bea Singer", "", "Singer, Bea")],
            song.Artists!);
        Assert.Equal(["GBAAA9700002"], song.Isrcs!);
    }

    [Fact]
    public void Genres_can_be_left_out_and_releases_capped()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        var answer = Answers.ForRecording(store, store.FindRecording(SongOne), genres: false, covers: true, releases: 1);
        Assert.Null(answer.Recording.Genres);
        Assert.Null(answer.Releases.Single().Genres);
        Assert.Null(answer.Licenses.Genres);
    }

    [Fact]
    public void A_release_has_its_whole_track_list_in_order()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        var release = Answers.ForRelease(store, store.FindRelease(FirstAlbum), genres: true, covers: true).Release;

        Assert.Null(release.Medium);
        Assert.Null(release.Track);
        var media = release.Media!;
        Assert.Equal([1, 2], media.Select(medium => medium.Position));
        Assert.All(media, medium => Assert.Equal(2, medium.Count));
        Assert.Equal([(1, "Song One"), (2, "Song Two\twith a tab")], media[0].TrackList!.Select(track => (track.Position, track.Title!)));
        Assert.Equal(SongTwo.ToString(), media[0].TrackList![1].Recording.Mbid);
        Assert.Equal(["Song Two\twith a tab"], media[1].TrackList!.Select(track => track.Title!));
        Assert.Null(media[0].Title);
        Assert.Equal("Bonus", media[1].Title);
        Assert.Equal(["77777777-0000-4000-8000-000000009001", "77777777-0000-4000-8000-000000009002"], media[0].TrackList!.Select(track => track.Mbid));
        Assert.Equal(media[0].TrackList![1].Recording.Artists, media[0].TrackList![1].Artists!);
    }

    [Fact]
    public void Without_the_derived_dump_there_are_no_genres()
    {
        using var folder = new WorkFolder();
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), genres: false);
        Assert.False(store.Manifest.Genres);
        var answer = Answers.ForRecording(store, store.FindRecording(SongOne), genres: true, covers: true, releases: 10);
        Assert.Null(answer.Recording.Genres);
        Assert.Null(answer.Licenses.Genres);
    }

    [Fact]
    public void Covers_left_out_or_not_in_the_export_give_only_the_address()
    {
        using var folder = new WorkFolder();
        using (var store = FakeDump.Build(Path.Combine(folder.Path, "with")))
        {
            var answer = Answers.ForRecording(store, store.FindRecording(SongOne), genres: true, covers: false, releases: 10);
            Assert.All(answer.Releases, release => Assert.Equal(new Answers.Cover(null, $"https://coverartarchive.org/release/{release.Mbid}/front"), release.Cover));
            Assert.Null(answer.Licenses.Cover);
        }
        using (var store = FakeDump.Build(Path.Combine(folder.Path, "without"), covers: false))
        {
            Assert.False(store.Manifest.Covers);
            var answer = Answers.ForRecording(store, store.FindRecording(SongOne), genres: true, covers: true, releases: 10);
            Assert.All(answer.Releases, release => Assert.Null(release.Cover.Front));
            Assert.Null(answer.Licenses.Cover);
        }
    }

    [Fact]
    public void Builds_from_the_bzip2_files_as_downloaded()
    {
        using var folder = new WorkFolder();
        var progress = new List<double>();
        var manifest = MusicBrainzBuilder.Build(FakeDump.Export, Path.Combine(FakeDump.Data, "dump-core.tar.bz2"), Path.Combine(FakeDump.Data, "dump-derived.tar.bz2"),
            Path.Combine(folder.Path, "build"), new SyncProgress(progress.Add), TestContext.Current.CancellationToken, Path.Combine(FakeDump.Data, "dump-covers.tar.bz2"));
        Assert.Equal(2, manifest.Recordings);
        Assert.True(manifest.Genres);
        Assert.True(manifest.Covers);
        Assert.Equal(1, manifest.FrontCovers);
        Assert.NotEmpty(progress);
        Assert.Equal(1.0, progress[^1], 3);
        using var store = new MusicBrainzStore(Path.Combine(folder.Path, "build"));
        Assert.Equal("Song One", Answers.RecordingOf(store, store.FindRecording(SongOne), true).Title);
    }

    [Fact]
    public void Refuses_a_schema_it_doesnt_know()
    {
        var builder = new MusicBrainzBuilder();
        var tar = FakeDump.Tar("core", (name, text) => name == "SCHEMA_SEQUENCE" ? "32\n" : text);
        Assert.Contains("schema 32", Assert.Throws<InvalidDataException>(() => builder.ReadCore(tar)).Message);
    }

    [Fact]
    public void Refuses_an_export_without_a_table_it_needs()
    {
        var builder = new MusicBrainzBuilder();
        var tar = FakeDump.Tar("core", (name, text) => name == "mbdump/track" ? null : text);
        Assert.Contains("mbdump/track", Assert.Throws<InvalidDataException>(() => builder.ReadCore(tar)).Message);
    }

    [Fact]
    public void Refuses_a_table_with_fewer_columns_than_it_needs()
    {
        var builder = new MusicBrainzBuilder();
        var tar = FakeDump.Tar("core", (name, text) => name == "mbdump/recording" ? "5000\t11111111-0000-4000-8000-000000005000\tSong One\n" : text);
        Assert.Contains("columns", Assert.Throws<InvalidDataException>(() => builder.ReadCore(tar)).Message);
    }

    [Fact]
    public void Finds_the_newest_downloaded_export_and_waits_for_its_genres()
    {
        using var folder = new WorkFolder();
        var root = Path.Combine(folder.Path, "musicbrainz");
        Assert.Null(MusicBrainzFolder.Newest(folder.Path));

        Directory.CreateDirectory(Path.Combine(root, "20261202-001001"));
        File.WriteAllText(Path.Combine(root, "20261202-001001", "mbdump.tar.bz2"), "");
        File.WriteAllText(Path.Combine(root, "20261202-001001", "mbdump-derived.tar.bz2"), "");
        Directory.CreateDirectory(Path.Combine(root, "20261205-002220"));
        File.WriteAllText(Path.Combine(root, "20261205-002220", "mbdump.tar.bz2.part"), "");
        Directory.CreateDirectory(Path.Combine(root, "not-an-export"));
        Assert.Equal("20261202-001001", MusicBrainzFolder.Newest(folder.Path)!.Name);

        File.Move(Path.Combine(root, "20261205-002220", "mbdump.tar.bz2.part"), Path.Combine(root, "20261205-002220", "mbdump.tar.bz2"));
        File.WriteAllText(Path.Combine(root, "20261205-002220", "mbdump-derived.tar.bz2.part"), "");
        Assert.Equal("20261202-001001", MusicBrainzFolder.Newest(folder.Path)!.Name); // its genres are still on their way

        File.Delete(Path.Combine(root, "20261205-002220", "mbdump-derived.tar.bz2.part"));
        File.WriteAllText(Path.Combine(root, "20261205-002220", "mbdump-cover-art-archive.tar.bz2.part"), "");
        Assert.Equal("20261202-001001", MusicBrainzFolder.Newest(folder.Path)!.Name); // and its covers

        File.Move(Path.Combine(root, "20261205-002220", "mbdump-cover-art-archive.tar.bz2.part"), Path.Combine(root, "20261205-002220", "mbdump-cover-art-archive.tar.bz2"));
        var newest = MusicBrainzFolder.Newest(folder.Path)!;
        Assert.Equal("20261205-002220", newest.Name);
        Assert.Null(newest.Derived); // not being downloaded: built without genres
        Assert.EndsWith("mbdump-cover-art-archive.tar.bz2", newest.Covers);

        Assert.True(MusicBrainzFolder.IsNewer(newest, null));
        Assert.True(MusicBrainzFolder.IsNewer(newest, new Manifest { Export = "20261202-001001" }));
        Assert.False(MusicBrainzFolder.IsNewer(newest, new Manifest { Export = "20261205-002220", Covers = true }));
        Assert.True(MusicBrainzFolder.IsNewer(newest with { Derived = "x" }, new Manifest { Export = "20261205-002220", Genres = false }));
        Assert.False(MusicBrainzFolder.IsNewer(newest with { Derived = "x" }, new Manifest { Export = "20261209-000000", Genres = false }));
        Assert.True(MusicBrainzFolder.IsNewer(newest, new Manifest { Export = "20261205-002220", Covers = false })); // built again with covers
        Assert.False(MusicBrainzFolder.IsNewer(newest, new Manifest { Export = "20261205-002220", Covers = true }));
    }

    [Fact]
    public void Builds_beside_the_one_in_use_and_switches_when_finished()
    {
        using var downloads = new WorkFolder();
        using var data = new WorkFolder();
        var export = Path.Combine(downloads.Path, "musicbrainz", FakeDump.Export);
        Directory.CreateDirectory(export);
        File.Copy(Path.Combine(FakeDump.Data, "dump-core.tar.bz2"), Path.Combine(export, "mbdump.tar.bz2"));
        File.Copy(Path.Combine(FakeDump.Data, "dump-derived.tar.bz2"), Path.Combine(export, "mbdump-derived.tar.bz2"));
        var fetched = MusicBrainzFolder.Newest(downloads.Path)!;

        Assert.Null(MusicBrainzFolder.Current(data.Path));
        var first = MusicBrainzFolder.Build(data.Path, fetched, null, TestContext.Current.CancellationToken);
        Assert.Equal(first, MusicBrainzFolder.Current(data.Path));
        Assert.EndsWith(FakeDump.Export, first);

        // The same export again goes in a folder beside it, then the old one goes.
        using var open = new MusicBrainzStore(first);
        var second = MusicBrainzFolder.Build(data.Path, fetched, null, TestContext.Current.CancellationToken);
        Assert.NotEqual(first, second);
        Assert.Equal(second, MusicBrainzFolder.Current(data.Path));
        Assert.False(Directory.Exists(Path.Combine(data.Path, "musicbrainz", "next")));
        open.Dispose();
        MusicBrainzFolder.RemoveOld(data.Path, second);
        Assert.False(Directory.Exists(first));
        Assert.True(Directory.Exists(second));
    }

    [Fact]
    public void A_failed_build_leaves_the_one_in_use()
    {
        using var downloads = new WorkFolder();
        using var data = new WorkFolder();
        var export = Path.Combine(downloads.Path, "musicbrainz", FakeDump.Export);
        Directory.CreateDirectory(export);
        File.Copy(Path.Combine(FakeDump.Data, "dump-core.tar.bz2"), Path.Combine(export, "mbdump.tar.bz2"));
        var good = MusicBrainzFolder.Build(data.Path, MusicBrainzFolder.Newest(downloads.Path)!, null, TestContext.Current.CancellationToken);

        var broken = Path.Combine(downloads.Path, "musicbrainz", "20261209-000000");
        Directory.CreateDirectory(broken);
        File.WriteAllBytes(Path.Combine(broken, "mbdump.tar.bz2"), File.ReadAllBytes(Path.Combine(FakeDump.Data, "dump-core.tar.bz2"))[..700]);
        Assert.ThrowsAny<InvalidDataException>(() => MusicBrainzFolder.Build(data.Path, MusicBrainzFolder.Newest(downloads.Path)!, null, TestContext.Current.CancellationToken));
        Assert.Equal(good, MusicBrainzFolder.Current(data.Path));
        Assert.False(Directory.Exists(Path.Combine(data.Path, "musicbrainz", "next")));
    }

    [Fact]
    public void A_replaced_build_closes_once_its_last_reader_is_done()
    {
        using var folder = new WorkFolder();
        var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        Assert.True(store.TryAcquire());
        store.Retire();
        Assert.False(store.Closed);
        Assert.Equal("Song One", store.Text(store.Recording(store.FindRecording(SongOne)).Name));
        store.Release();
        Assert.True(store.Closed);
        Assert.False(store.TryAcquire());
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
