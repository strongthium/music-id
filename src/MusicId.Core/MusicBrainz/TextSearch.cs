namespace Strongthium.MusicId.MusicBrainz;

/// <summary>A text search: any of artist, title and album, with title or album given; the length in seconds when known
/// (null when not).</summary>
public sealed record TextQuery(string? Artist, string? Title, string? Album, int? Duration);

/// <summary>What a text search found: a recording (with the release that matched the album, when one was asked for),
/// or for a search by album alone, a release with <see cref="Recording"/> -1.</summary>
public readonly record struct TextMatch(int Recording, int Release, float Score);

/// <summary>
/// Finds recordings, or releases, by their names, from a build's search files:
/// <list type="number">
/// <item>candidates come from the index: by title and artist together first, then by title alone (the most released
/// first), all by the base key (<see cref="TextKey.Base"/>);</item>
/// <item>each is scored from 0 to 1 on what was asked: title (weight 0.45), artist (0.35), album (0.1) and length
/// (0.1), each the likeness of the whole keys (<see cref="TextKey.Similarity"/>), over the weights of what was
/// asked;</item>
/// <item>scores of <see cref="MinScore"/> and above count, best first, then the most released.</item>
/// </list>
/// </summary>
public static class TextSearch
{
    /// <summary>The least score a result has.</summary>
    public const float MinScore = 0.6f;

    public const float TitleWeight = 0.45f, ArtistWeight = 0.35f, AlbumWeight = 0.1f, LengthWeight = 0.1f;

    /// <summary>The most candidates scored, and the most releases a search by album looks at.</summary>
    public const int MaxCandidates = 2000, MaxAlbumReleases = 5000;

    /// <summary>A length within this many seconds scores fully, and one this far off or more scores nothing.</summary>
    public const int LengthExact = 2, LengthNone = 30;

    public static List<TextMatch> Search(MusicBrainzStore store, TextQuery query, int limit)
    {
        var artists = string.IsNullOrWhiteSpace(query.Artist) ? [] : TextKey.ArtistKeys(query.Artist);
        var artistScores = new Dictionary<uint, float>();
        float ArtistScore(uint credit)
        {
            if (!artistScores.TryGetValue(credit, out var score)) artistScores[credit] = score = CreditScore(store, credit, artists);
            return score;
        }

        // The releases an album names, for scoring recordings on them, or as the answers of a search by album alone.
        Name? album = string.IsNullOrWhiteSpace(query.Album) ? null : new Name(query.Album);
        Dictionary<int, float>? albumReleases = null;
        if (album is { } a)
        {
            albumReleases = [];
            foreach (var artist in artists) Take(store.ReleasesTitledBy(a.Hash, TextKey.Hash(artist)), albumReleases, MaxAlbumReleases);
            Take(store.ReleasesTitled(a.Hash), albumReleases, MaxAlbumReleases);
            foreach (var release in albumReleases.Keys) albumReleases[release] = a.Score(store.Text(store.Release(release).Name));
        }

        var found = new List<(TextMatch Match, uint Rank)>();
        if (string.IsNullOrWhiteSpace(query.Title))
        {
            if (albumReleases is null) return [];
            // The album stands in for the title: it takes the weight of both.
            foreach (var (release, albumScore) in albumReleases)
            {
                var weights = TitleWeight + AlbumWeight;
                var total = albumScore * weights;
                if (artists.Count > 0)
                {
                    total += ArtistWeight * ArtistScore(store.Release(release).Credit);
                    weights += ArtistWeight;
                }
                found.Add((new TextMatch(-1, release, total / weights), 0));
            }
        }
        else
        {
            var title = new Name(query.Title);
            var candidates = new Dictionary<int, float>();
            foreach (var artist in artists) Take(store.RecordingsTitledBy(title.Hash, TextKey.Hash(artist)), candidates, MaxCandidates);
            Take(store.RecordingsTitled(title.Hash), candidates, MaxCandidates);

            foreach (var recording in candidates.Keys)
            {
                ref readonly var record = ref store.Recording(recording);
                var total = TitleWeight * title.Score(store.Text(record.Name));
                var weights = TitleWeight;
                if (artists.Count > 0)
                {
                    total += ArtistWeight * ArtistScore(record.Credit);
                    weights += ArtistWeight;
                }
                var release = -1;
                if (albumReleases is not null)
                {
                    var best = 0f;
                    foreach (var track in store.TracksOf(recording))
                    {
                        var on = (int)store.Medium(store.Track(track).Medium).Release;
                        if (albumReleases.TryGetValue(on, out var score) && score > best)
                        {
                            best = score;
                            release = on;
                        }
                    }
                    total += AlbumWeight * best;
                    weights += AlbumWeight;
                }
                if (query.Duration is int seconds && record.Length > 0)
                {
                    total += LengthWeight * LengthScore(record.Length / 1000.0, seconds);
                    weights += LengthWeight;
                }
                found.Add((new TextMatch(recording, release, total / weights), record.TrackCount));
            }
        }

        return [.. found
            .Where(item => item.Match.Score >= MinScore)
            .OrderByDescending(item => item.Match.Score)
            .ThenByDescending(item => item.Rank)
            .ThenBy(item => item.Match.Recording)
            .ThenBy(item => item.Match.Release)
            .Take(limit)
            .Select(item => item.Match)];
    }

    /// <summary>A title or album as asked, ready to compare with others.</summary>
    private readonly struct Name(string text)
    {
        private readonly string whole = TextKey.Normalize(text);
        private readonly string @base = TextKey.Base(text);

        public ulong Hash => TextKey.Hash(@base);

        /// <summary>How well another title matches: the whole keys' likeness, or 0.9 for the same title with something
        /// in brackets or after a dash added or left out ("Song" and "Song (Live)").</summary>
        public float Score(string other)
        {
            var otherWhole = TextKey.Normalize(other);
            if (otherWhole == whole) return 1;
            var otherBase = TextKey.Base(other);
            return Math.Max(TextKey.Similarity(whole, otherWhole), 0.9f * (otherBase == @base ? 1 : TextKey.Similarity(@base, otherBase)));
        }
    }

    /// <summary>How well a credit matches the artist asked for: the whole credit against the whole name asked, or any
    /// one artist in it against the name or its first part (a little less).</summary>
    private static float CreditScore(MusicBrainzStore store, uint credit, IReadOnlyList<string> artists)
    {
        var whole = new System.Text.StringBuilder();
        var best = 0f;
        foreach (var name in store.Credit(credit))
        {
            whole.Append(name.Name).Append(name.Join);
            var key = TextKey.Normalize(name.Name);
            foreach (var artist in artists) best = Math.Max(best, 0.95f * TextKey.Similarity(artist, key));
        }
        return Math.Max(best, TextKey.Similarity(artists[0], TextKey.Normalize(whole.ToString())));
    }

    private static float LengthScore(double length, int asked)
    {
        var off = Math.Abs(length - asked);
        return off <= LengthExact ? 1 : (float)Math.Max(0, 1 - (off - LengthExact) / (LengthNone - LengthExact));
    }

    private static void Take(ReadOnlySpan<SearchEntry> entries, Dictionary<int, float> into, int most)
    {
        foreach (var entry in entries)
        {
            if (into.Count >= most) return;
            into.TryAdd((int)entry.Item, 0);
        }
    }
}
