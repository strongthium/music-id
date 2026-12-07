using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.Tests;

/// <summary>The text search: its keys, and finding recordings and releases in the made-up export.</summary>
public sealed class SearchTests : IDisposable
{
    private readonly WorkFolder folder = new();

    public void Dispose() => folder.Dispose();

    // Two more recordings called Song One: one by someone else, and a radio edit by Ada Band.
    internal static string? MoreSongs(string name, string text) => name switch
    {
        "mbdump/artist_credit" => text + "3\tSomeone Else\t1\t1\t2021-01-01 00:00:00+00\t0\tcccccccc-0000-4000-8000-000000000003\n",
        "mbdump/artist_credit_name" => text + "3\t0\t2\tSomeone Else\t\n",
        "mbdump/recording" => text
            + "5002\t11111111-0000-4000-8000-000000005002\tSong One\t3\t200000\t\t0\t2017-05-15 00:00:00+00\tf\n"
            + "5003\t11111111-0000-4000-8000-000000005003\tSong One - Radio Edit\t1\t180000\t\t0\t2017-05-15 00:00:00+00\tf\n",
        _ => text,
    };

    private static Guid Recording(int id) => Guid.Parse($"11111111-0000-4000-8000-00000000{id:0000}");

    private static Guid Release(int id) => Guid.Parse($"22222222-0000-4000-8000-000000000{id:000}");

    [Theory]
    [InlineData("The Beatles", "beatles")]
    [InlineData("Beyoncé", "beyonce")]
    [InlineData("AC/DC", "ac dc")]
    [InlineData("Simon & Garfunkel", "simon and garfunkel")]
    [InlineData("  Song\tTwo  ", "song two")]
    [InlineData("Ｆｕｌｌ Ｗｉｄｔｈ", "full width")]
    [InlineData("!!!", "!!!")]
    [InlineData("The The", "the the")]
    [InlineData("", "")]
    public void Keys_fold_case_accents_punctuation_and_the(string text, string key) => Assert.Equal(key, TextKey.Normalize(text));

    [Theory]
    [InlineData("Song (Remastered 2011)", "song")]
    [InlineData("Song [Live] (Bonus)", "song")]
    [InlineData("Song - Radio Edit", "song")]
    [InlineData("Part 1 – The Beginning", "part 1")]
    [InlineData("(Intro)", "intro")]
    [InlineData("Song", "song")]
    public void Base_keys_leave_out_brackets_and_dash_suffixes(string text, string key) => Assert.Equal(key, TextKey.Base(text));

    [Fact]
    public void An_artist_is_tried_whole_and_by_its_first_name()
    {
        Assert.Equal(["ada band feat bea singer", "ada band"], TextKey.ArtistKeys("Ada Band feat. Bea Singer"));
        Assert.Equal(["ada band bea singer", "ada band"], TextKey.ArtistKeys("Ada Band, Bea Singer"));
        Assert.Equal(["simon and garfunkel", "simon"], TextKey.ArtistKeys("Simon & Garfunkel"));
        Assert.Equal(["ada band"], TextKey.ArtistKeys("Ada Band"));
        Assert.Empty(TextKey.ArtistKeys("  "));
    }

    [Fact]
    public void Hashes_and_likeness_are_stable()
    {
        Assert.Equal(TextKey.Hash("song one"), TextKey.Hash("song one"));
        Assert.NotEqual(TextKey.Hash("song one"), TextKey.Hash("song two"));
        Assert.NotEqual(TextKey.Hash(TextKey.Hash("a"), TextKey.Hash("b")), TextKey.Hash(TextKey.Hash("b"), TextKey.Hash("a")));
        // FNV-1a and the finalizer are fixed, so a build's files mean the same to every copy of music-id.
        Assert.Equal(TextKey.Hash("song one"), TextKey.Hash(new string("song one".ToCharArray())));
        Assert.Equal(1f, TextKey.Similarity("abc", "abc"));
        Assert.Equal(2f / 3, TextKey.Similarity("abc", "abd"), 4);
        Assert.Equal(0f, TextKey.Similarity("", "abc"));
    }

    [Fact]
    public void The_build_keeps_search_files_sorted_by_key_most_released_first()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: MoreSongs);
        foreach (var file in (string[])[SearchFiles.Titles, SearchFiles.TitleArtists, SearchFiles.Albums, SearchFiles.AlbumArtists])
            Assert.True(new FileInfo(Path.Combine(store.Folder, file)).Length > 0, file);

        var titled = store.RecordingsTitled(TextKey.Hash("song one")).ToArray();
        Assert.Equal(3, titled.Length);   // Song One twice, and the radio edit by its base key
        Assert.Equal(store.FindRecording(Recording(5000)), (int)titled[0].Item);   // on three releases
        Assert.Single(store.RecordingsTitledBy(TextKey.Hash("song one"), TextKey.Hash("someone else")).ToArray());
        Assert.Equal(2, store.RecordingsTitledBy(TextKey.Hash("song one"), TextKey.Hash("ada band")).Length);
        Assert.Equal(store.FindRelease(Release(100)), (int)Assert.Single(store.ReleasesTitled(TextKey.Hash("first album")).ToArray()).Item);
        Assert.Empty(store.RecordingsTitled(TextKey.Hash("nothing like it")).ToArray());
    }

    [Fact]
    public void Finds_a_recording_by_title_and_artist()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: MoreSongs);
        var found = TextSearch.Search(store, new TextQuery("Ada Band", "Song One", null, null), 10);
        Assert.Equal(store.FindRecording(Recording(5000)), found[0].Recording);
        Assert.Equal(1f, found[0].Score);
        Assert.Equal(store.FindRecording(Recording(5003)), found[1].Recording);   // the radio edit, by its base title
        Assert.True(found[1].Score is > 0.9f and < 1f);
        Assert.All(found, match => Assert.Equal(-1, match.Release));
        // Someone else's Song One scores lower, if at all.
        var other = found.FindIndex(match => match.Recording == store.FindRecording(Recording(5002)));
        Assert.True(other == -1 || other == 2);

        // Case, accents and a featured artist don't get in the way.
        var two = TextSearch.Search(store, new TextQuery("ADA BAND feat. Bea Singer", "song two with a tab", null, null), 1);
        Assert.Equal(store.FindRecording(Recording(5001)), Assert.Single(two).Recording);
        Assert.Equal(store.FindRecording(Recording(5000)), TextSearch.Search(store, new TextQuery("Adá Band", "SÓNG ONE", null, null), 1)[0].Recording);
    }

    [Fact]
    public void Without_an_artist_the_most_released_comes_first()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: MoreSongs);
        var found = TextSearch.Search(store, new TextQuery(null, "Song One", null, null), 10);
        Assert.Equal(3, found.Count);
        Assert.Equal(store.FindRecording(Recording(5000)), found[0].Recording);
        Assert.Equal(store.FindRecording(Recording(5002)), found[1].Recording);   // the same score; on no release
        Assert.Equal(store.FindRecording(Recording(5003)), found[2].Recording);
        Assert.Single(TextSearch.Search(store, new TextQuery(null, "Song One", null, null), 1));
    }

    [Fact]
    public void The_length_and_the_album_count_too()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: MoreSongs);
        var near = TextSearch.Search(store, new TextQuery("Ada Band", "Song One", null, 215), 1)[0];
        var far = TextSearch.Search(store, new TextQuery("Ada Band", "Song One", null, 300), 10).Single(match => match.Recording == near.Recording);
        Assert.Equal(1f, near.Score);
        Assert.True(far.Score < near.Score);

        // The album names the release: Song One is on Live Bootleg (as "Song One (live)").
        var live = TextSearch.Search(store, new TextQuery("Ada Band", "Song One", "Live Bootleg", null), 1)[0];
        Assert.Equal(store.FindRecording(Recording(5000)), live.Recording);
        Assert.Equal(store.FindRelease(Release(102)), live.Release);
        Assert.Equal(1f, live.Score);
    }

    [Fact]
    public void An_album_alone_finds_releases()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: MoreSongs);
        var found = TextSearch.Search(store, new TextQuery("Ada Band", null, "first album", null), 5);
        var match = Assert.Single(found);
        Assert.Equal(-1, match.Recording);
        Assert.Equal(store.FindRelease(Release(100)), match.Release);
        Assert.Equal(1f, match.Score);
    }

    [Fact]
    public void Nothing_is_found_for_what_isnt_there()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: MoreSongs);
        Assert.Empty(TextSearch.Search(store, new TextQuery("Ada Band", "Not A Song", null, null), 5));
        Assert.Empty(TextSearch.Search(store, new TextQuery(null, null, "No Such Album", null), 5));
        Assert.Empty(TextSearch.Search(store, new TextQuery("Ada Band", null, null, null), 5));
    }
}
