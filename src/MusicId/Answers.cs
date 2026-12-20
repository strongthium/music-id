using System.Text.Json.Serialization;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId;

/// <summary>
/// The recording and release objects of the API, from a MusicBrainz build, in the contract's shape: values that are
/// missing are left out. The same objects make the answers of /v1/recording, /v1/release and, later, the lookups.
/// </summary>
internal static class Answers
{
    public const int DefaultReleases = 10;
    public const int MaxReleases = 100;
    public const string CoverArtArchive = "https://coverartarchive.org/release/";
    public const string CoverArtArchiveGroup = "https://coverartarchive.org/release-group/";

    /// <summary>A name of an artist credit. <see cref="SortName"/> is the artist's own, such as "Singer, Bea".</summary>
    public sealed record Artist(string? Mbid, string Name, string Join, string? SortName = null);

    public sealed record Genre(string Name, int Count);

    public sealed record Recording(string Mbid, string Title, long? Length, IReadOnlyList<Artist>? Artists, IReadOnlyList<Genre>? Genres, IReadOnlyList<string>? Isrcs = null);

    public sealed record Group(string Mbid, string? Type, IReadOnlyList<string>? Secondary, string? First);

    /// <summary>A track: its own MBID, and its own artists, which can differ from its recording's.</summary>
    public sealed record Track(int Position, string? Number, string? Title, long? Length, string? Mbid = null, IReadOnlyList<Artist>? Artists = null);

    /// <summary>A track of a release's whole track list: the track, and its recording.</summary>
    public sealed record ListedTrack(int Position, string? Number, string? Title, long? Length, string Mbid, IReadOnlyList<Artist>? Artists, Recording Recording);

    /// <summary>A medium, with its own title when it has one (a disc subtitle); <see cref="TrackList"/> only in a release's
    /// own answer.</summary>
    public sealed record Medium(int Position, int Count, string? Format, int Tracks, string? Title = null, IReadOnlyList<ListedTrack>? TrackList = null);

    /// <summary>A release's front cover at the Cover Art Archive. <see cref="Front"/> says whether the release has one,
    /// from the Archive's index (left out when it isn't known); <see cref="Thumbnails"/> are its smaller sizes, when it
    /// does; <see cref="GroupUrl"/> is its release group's front cover, from another release of the group, when the
    /// release has none of its own.</summary>
    public sealed record Cover(bool? Front, string Url, Thumbnails? Thumbnails = null, string? GroupUrl = null);

    /// <summary>The Cover Art Archive's smaller sizes of an image, by their width in pixels, as the Archive names them.</summary>
    public sealed record Thumbnails(
        [property: JsonPropertyName("250")] string Small,
        [property: JsonPropertyName("500")] string Medium,
        [property: JsonPropertyName("1200")] string Large);

    public sealed record Release(
        string Mbid, string Title, IReadOnlyList<Artist>? Artists, string? Date, string? Country, string? Status, string? Language, string? Script, Group? Group,
        string? Label, string? Catalog, string? Barcode, Medium? Medium, Track? Track, Cover Cover, IReadOnlyList<Genre>? Genres,
        IReadOnlyList<Medium>? Media = null);

    public sealed record Licenses(string Musicbrainz, string? Genres = null, string? Acoustid = null, string? Cover = null);

    public sealed record RecordingAnswer(Recording Recording, IReadOnlyList<Release> Releases, Licenses Licenses);

    public sealed record ReleaseAnswer(Release Release, Licenses Licenses);

    /// <summary>The licenses of what an answer holds: genres and the front-cover flags come from MusicBrainz files under
    /// CC BY-NC-SA 3.0, and are named only when they're asked for and there.</summary>
    public static Licenses LicensesFor(MusicBrainzStore store, bool genres, bool covers, bool acoustId = false) =>
        new("CC0-1.0", genres && store.Manifest.Genres ? "CC-BY-NC-SA-3.0" : null, acoustId ? "CC-BY-SA-3.0" : null,
            covers && store.Manifest.Covers ? "CC-BY-NC-SA-3.0" : null);

    public static RecordingAnswer ForRecording(MusicBrainzStore store, int recording, bool genres, bool covers, int releases) =>
        new(RecordingOf(store, recording, genres), ReleasesOf(store, recording, genres, covers, releases), LicensesFor(store, genres, covers));

    public static ReleaseAnswer ForRelease(MusicBrainzStore store, int release, bool genres, bool covers) =>
        new(ReleaseOf(store, release, track: null, genres, covers, wholeTrackList: true), LicensesFor(store, genres, covers));

    public static Recording RecordingOf(MusicBrainzStore store, int index, bool genres)
    {
        ref readonly var record = ref store.Recording(index);
        return new Recording(
            store.RecordingMbid(index).ToString(),
            store.Text(record.Name),
            record.Length == 0 ? null : record.Length,
            ArtistsOf(store, record.Credit),
            genres ? GenresOf(store, store.RecordingGenres(index)) : null,
            store.Isrcs(index).ToList() is { Count: > 0 } isrcs ? isrcs : null);
    }

    /// <summary>The releases a recording is on, most likely first: official, then not a compilation, then earliest,
    /// then albums; at most <paramref name="limit"/>, each with the medium and track it's on.</summary>
    public static IReadOnlyList<Release> ReleasesOf(MusicBrainzStore store, int recording, bool genres, bool covers, int limit)
    {
        // One track for each release: its first.
        var seen = new Dictionary<uint, uint>();
        foreach (var track in store.TracksOf(recording))
        {
            var release = store.Medium(store.Track(track).Medium).Release;
            if (!seen.TryGetValue(release, out var kept) || track < kept) seen[release] = track;
        }
        var rank = Ranking(store);
        return [.. seen
            .Select(pair => (Release: pair.Key, Track: pair.Value, Key: rank(pair.Key)))
            .OrderBy(item => item.Key)
            .ThenBy(item => item.Release)
            .Take(limit)
            .Select(item => ReleaseOf(store, (int)item.Release, item.Track, genres, covers, wholeTrackList: false))];
    }

    /// <summary>How likely a release is to be the one meant, as a key to sort by, smallest first: official, then not a
    /// compilation, then earliest, then albums.</summary>
    public static Func<uint, (int Official, int Compilation, uint Date, int Album)> Ranking(MusicBrainzStore store)
    {
        var official = (byte)Math.Max(0, store.Manifest.Statuses.IndexOf("official"));
        var album = (byte)Math.Max(0, store.Manifest.PrimaryTypes.IndexOf("album"));
        var compilationBit = store.Manifest.SecondaryTypes.IndexOf("compilation") is var c and > 0 ? 1u << (c - 1) : 0u;
        return index =>
        {
            ref readonly var release = ref store.Release((int)index);
            var group = release.Group == uint.MaxValue ? default : store.Group((int)release.Group);
            return (release.Status == official && official != 0 ? 0 : 1,
                (group.Secondary & compilationBit) != 0 ? 1 : 0,
                release.Date == 0 ? uint.MaxValue : release.Date,
                group.Primary == album && album != 0 ? 0 : 1);
        };
    }

    /// <summary>A release. With <paramref name="track"/>, the medium and track it's on; with <paramref name="medium"/>
    /// instead, that medium alone (a disc found by its disc ID).</summary>
    public static Release ReleaseOf(MusicBrainzStore store, int index, uint? track, bool genres, bool covers, bool wholeTrackList, long? medium = null)
    {
        ref readonly var record = ref store.Release(index);
        var mbid = store.ReleaseMbid(index).ToString();
        Group? group = null;
        IReadOnlyList<Genre>? groupGenres = null;
        if (record.Group != uint.MaxValue)
        {
            ref readonly var g = ref store.Group((int)record.Group);
            var secondary = store.SecondaryTypeNames(g.Secondary).ToList();
            group = new Group(store.GroupMbid((int)record.Group).ToString(), store.PrimaryTypeName(g.Primary), secondary.Count > 0 ? secondary : null, MusicBrainzStore.DateText(g.FirstDate)?[..4]);
            if (genres) groupGenres = GenresOf(store, store.GroupGenres((int)record.Group));
        }

        Medium? onMedium = medium is { } m0 ? MediumOf(store, m0, record.MediumCount, null) : null;
        Track? on = null;
        if (track is { } t)
        {
            ref readonly var tr = ref store.Track(t);
            onMedium = MediumOf(store, tr.Medium, record.MediumCount, null);
            on = new Track((int)tr.Position, store.TextOrNull(tr.Number), store.TextOrNull(tr.Name), tr.Length == 0 ? null : tr.Length, store.TrackMbid(t).ToString(), ArtistsOf(store, tr.Credit));
        }
        List<Medium>? media = null;
        if (wholeTrackList)
        {
            media = [];
            for (var m = record.MediumFirst; m < record.MediumFirst + record.MediumCount; m++)
            {
                var (first, count) = store.MediumTracks(m);
                var listed = new List<ListedTrack>(count);
                for (var i = first; i < first + count; i++)
                {
                    ref readonly var tr = ref store.Track(i);
                    listed.Add(new ListedTrack((int)tr.Position, store.TextOrNull(tr.Number), store.TextOrNull(tr.Name), tr.Length == 0 ? null : tr.Length,
                        store.TrackMbid(i).ToString(), ArtistsOf(store, tr.Credit),
                        RecordingOf(store, (int)tr.Recording, genres: false)));
                }
                media.Add(MediumOf(store, m, record.MediumCount, listed));
            }
        }

        return new Release(
            mbid,
            store.Text(record.Name),
            ArtistsOf(store, record.Credit),
            MusicBrainzStore.DateText(record.Date),
            store.CountryCode(record.Country),
            store.StatusName(record.Status),
            store.LanguageCode(record.Language),
            store.ScriptCode(record.Script),
            group,
            store.TextOrNull(record.Label),
            store.TextOrNull(record.Catalog),
            store.TextOrNull(record.Barcode),
            onMedium,
            on,
            CoverOf(store, record, mbid, group?.Mbid, covers),
            groupGenres,
            media);
    }

    /// <summary>The release's front cover: only its address when the Archive's index isn't asked for or wasn't read.</summary>
    private static Cover CoverOf(MusicBrainzStore store, in ReleaseRecord record, string mbid, string? group, bool covers)
    {
        var url = CoverArtArchive + mbid + "/front";
        if (!covers || !store.Manifest.Covers) return new Cover(null, url);
        if ((record.Flags & ReleaseRecord.FrontCover) != 0) return new Cover(true, url, new Thumbnails(url + "-250", url + "-500", url + "-1200"));
        return new Cover(false, url, GroupUrl: (record.Flags & ReleaseRecord.GroupFrontCover) != 0 && group is not null ? CoverArtArchiveGroup + group + "/front" : null);
    }

    private static Medium MediumOf(MusicBrainzStore store, long index, int mediumCount, List<ListedTrack>? tracks)
    {
        ref readonly var medium = ref store.Medium(index);
        return new Medium(medium.Position, mediumCount, store.FormatName(medium.Format), (int)medium.TrackCount, store.TextOrNull(medium.Name), tracks);
    }

    private static IReadOnlyList<Artist>? ArtistsOf(MusicBrainzStore store, uint credit)
    {
        var artists = store.Credit(credit).Select(name => new Artist(name.Artist?.ToString(), name.Name, name.Join, name.SortName)).ToList();
        return artists.Count > 0 ? artists : null;
    }

    private static IReadOnlyList<Genre>? GenresOf(MusicBrainzStore store, ReadOnlySpan<GenreLink> links)
    {
        if (links.IsEmpty) return null;
        var genres = new List<Genre>(links.Length);
        foreach (var link in links)
            if (store.GenreName(link.Genre) is { } name) genres.Add(new Genre(name, link.Count));
        return genres.Count > 0 ? genres : null;
    }
}
