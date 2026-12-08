using System.Text.Json;
using Strongthium.MusicId.AcoustId;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId;

/// <summary>
/// <c>POST /v1/lookup</c> and <c>POST /v1/search</c>: reading the request, finding, and answering with the recording and
/// release objects of <see cref="Answers"/>.
/// </summary>
internal static class Lookups
{
    public const int DefaultLimit = 5;
    public const int MaxLimit = 25;
    public const int MaxText = 1000;

    /// <summary>The longest song a duration can say, in seconds: a day.</summary>
    public const int MaxDuration = 86_400;

    /// <summary>What both requests share.</summary>
    public sealed record Common(int? Duration, int Limit, bool Genres, int Releases, bool Covers = true);

    public sealed record LookupRequest(uint[] Fingerprint, Common Common);

    public sealed record SearchRequest(TextQuery Query, Common Common);

    /// <summary>A result of either: a recording with its releases, or for a search by album alone, a release with its
    /// whole track list.</summary>
    public sealed record Result(double Score, string By, string? Acoustid, Answers.Recording? Recording, IReadOnlyList<Answers.Release> Releases,
        Submitted? Submitted = null);

    /// <summary>The tags most often sent with an AcoustID's fingerprints, for one with no recording: what people's own
    /// files said, unchecked. Missing values are left out.</summary>
    public sealed record Submitted(string? Title, string? Artist, string? Album, string? AlbumArtist, int? Track, int? Disc, int? Year, int Submissions)
    {
        /// <summary>The tags tidied for an answer: text without the spaces around it, and numbers from 1 up.</summary>
        public static Submitted? From(SubmittedTags? tags) => tags is null ? null
            : new(Tidy(tags.Title), Tidy(tags.Artist), Tidy(tags.Album), Tidy(tags.AlbumArtist), Count(tags.Track), Count(tags.Disc), Count(tags.Year), tags.Submissions);

        static string? Tidy(string? text) => text?.Trim() is { Length: > 0 } trimmed ? trimmed : null;

        static int? Count(long? number) => number is > 0 and <= int.MaxValue ? (int)number : null;
    }

    public sealed record ResultsAnswer(IReadOnlyList<Result> Results, Answers.Licenses Licenses);

    // ---- Reading requests ----

    public static string? ReadLookup(JsonElement body, out LookupRequest? request)
    {
        request = null;
        if (ReadCommon(body, out var common) is { } problem) return problem;
        var hasText = body.TryGetProperty("fingerprint", out var text) && text.ValueKind != JsonValueKind.Null;
        var hasRaw = body.TryGetProperty("fingerprint_raw", out var raw) && raw.ValueKind != JsonValueKind.Null;
        if (hasText == hasRaw) return hasText ? "give fingerprint or fingerprint_raw, not both" : "fingerprint is missing: Chromaprint's compressed fingerprint, as fpcalc prints it";

        uint[] values;
        if (hasText)
        {
            if (text.ValueKind != JsonValueKind.String) return "fingerprint is a string: Chromaprint's compressed fingerprint, as fpcalc prints it";
            if (!Chromaprint.TryDecode(text.GetString()!, out values, out var algorithm, out var why))
                return "that isn't a Chromaprint fingerprint: " + char.ToLowerInvariant(why[0]) + why[1..].TrimEnd('.');
            if (algorithm != Chromaprint.DefaultAlgorithm)
                return $"the fingerprint was made with Chromaprint's algorithm {algorithm}; AcoustID's data, and so music-id, uses its default, {Chromaprint.DefaultAlgorithm}";
        }
        else
        {
            if (raw.ValueKind != JsonValueKind.Array) return "fingerprint_raw is an array of 32-bit integers";
            values = new uint[raw.GetArrayLength()];
            var i = 0;
            foreach (var value in raw.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < int.MinValue || number > uint.MaxValue)
                    return "fingerprint_raw is an array of 32-bit integers";
                values[i++] = unchecked((uint)number);
            }
        }
        if (values.Length == 0) return "the fingerprint has no values";
        request = new LookupRequest(values, common!);
        return null;
    }

    public static string? ReadSearch(JsonElement body, out SearchRequest? request)
    {
        request = null;
        if (ReadCommon(body, out var common) is { } problem) return problem;
        string? artist = null, title = null, album = null;
        foreach (var (name, set) in new (string, Action<string?>)[] { ("artist", v => artist = v), ("title", v => title = v), ("album", v => album = v) })
        {
            if (!body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.String) return $"{name} is a string";
            var text = value.GetString()!.Trim();
            if (text.Length > MaxText) return $"{name} is at most {MaxText} characters";
            set(text.Length == 0 ? null : text);
        }
        if (title is null && album is null) return "give a title or an album (an artist alone is too little to go on)";
        request = new SearchRequest(new TextQuery(artist, title, album, common!.Duration), common);
        return null;
    }

    private static string? ReadCommon(JsonElement body, out Common? common)
    {
        common = null;
        int? duration = null;
        if (body.TryGetProperty("duration", out var d) && d.ValueKind != JsonValueKind.Null)
        {
            if (d.ValueKind != JsonValueKind.Number || !d.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds <= 0 || seconds > MaxDuration)
                return $"duration is the song's length in seconds, a number above 0 and at most {MaxDuration:N0}; leave it out when it isn't known";
            duration = Math.Max(1, (int)Math.Round(seconds, MidpointRounding.AwayFromZero));
        }
        if (Integer(body, "limit", DefaultLimit, 1, MaxLimit, out var limit) is { } badLimit) return badLimit;
        if (Integer(body, "releases", Answers.DefaultReleases, 0, Answers.MaxReleases, out var releases) is { } badReleases) return badReleases;
        var genres = true;
        if (body.TryGetProperty("genres", out var g) && g.ValueKind != JsonValueKind.Null)
        {
            if (g.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "genres is true or false";
            genres = g.GetBoolean();
        }
        var covers = true;
        if (body.TryGetProperty("covers", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (c.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "covers is true or false";
            covers = c.GetBoolean();
        }
        common = new Common(duration, limit, genres, releases, covers);
        return null;
    }

    private static string? Integer(JsonElement body, string name, int otherwise, int least, int most, out int value)
    {
        value = otherwise;
        if (!body.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out value) || value < least || value > most)
            return $"{name} is a whole number from {least} to {most}";
        return null;
    }

    // ---- Answering ----

    /// <summary>The recordings a fingerprint matches: each AcoustID found, best first, gives its recordings that are in
    /// this MusicBrainz build, the most submitted first; a recording comes once, from its best AcoustID. An AcoustID with no
    /// recording in the build answers alone.</summary>
    public static ResultsAnswer Lookup(AcoustIdStore acoustId, MusicBrainzStore store, LookupRequest request)
    {
        var common = request.Common;
        var results = new List<Result>();
        var seen = new HashSet<int>();
        foreach (var match in FingerprintMatcher.Match(acoustId, request.Fingerprint, common.Duration))
        {
            var gid = acoustId.AcoustIdOf(match.Track).ToString();
            var inBuild = false;
            foreach (var (mbid, _) in acoustId.Recordings(match.Track))
            {
                var recording = store.FindRecording(mbid);
                if (recording < 0) continue;
                inBuild = true;
                if (!seen.Add(recording)) continue;
                results.Add(new Result(Score(match.Score), "fingerprint", gid,
                    Answers.RecordingOf(store, recording, common.Genres), Answers.ReleasesOf(store, recording, common.Genres, common.Covers, common.Releases)));
                if (results.Count == common.Limit) return new ResultsAnswer(results, Answers.LicensesFor(store, common.Genres, common.Covers, acoustId: true));
            }

            // An AcoustID with no recording in MusicBrainz (no link, or links to recordings MusicBrainz no longer has)
            // is still an answer: the AcoustID, with the tags people sent for it, if any.
            if (!inBuild)
            {
                results.Add(new Result(Score(match.Score), "fingerprint", gid, null, [], Submitted.From(acoustId.Submitted(match.Track))));
                if (results.Count == common.Limit) return new ResultsAnswer(results, Answers.LicensesFor(store, common.Genres, common.Covers, acoustId: true));
            }
        }
        return new ResultsAnswer(results, Answers.LicensesFor(store, common.Genres, common.Covers, acoustId: true));
    }

    /// <summary>The recordings, or releases, a text search finds. A release that matched the album asked for comes first
    /// among a recording's releases.</summary>
    public static ResultsAnswer Search(MusicBrainzStore store, SearchRequest request)
    {
        var common = request.Common;
        var results = new List<Result>();
        foreach (var match in TextSearch.Search(store, request.Query, common.Limit))
        {
            if (match.Recording < 0)
            {
                results.Add(new Result(Score(match.Score), "text", null, null,
                    [Answers.ReleaseOf(store, match.Release, track: null, common.Genres, common.Covers, wholeTrackList: true)]));
                continue;
            }
            var releases = Answers.ReleasesOf(store, match.Recording, common.Genres, common.Covers, common.Releases);
            if (match.Release >= 0 && common.Releases > 0)
            {
                var mbid = store.ReleaseMbid(match.Release).ToString();
                if (releases.Count == 0 || releases[0].Mbid != mbid)
                {
                    uint? track = null;
                    foreach (var t in store.TracksOf(match.Recording))
                        if (store.Medium(store.Track(t).Medium).Release == match.Release && (track is null || t < track)) track = t;
                    var matched = Answers.ReleaseOf(store, match.Release, track, common.Genres, common.Covers, wholeTrackList: false);
                    releases = [matched, .. releases.Where(release => release.Mbid != mbid).Take(common.Releases - 1)];
                }
            }
            results.Add(new Result(Score(match.Score), "text", null, Answers.RecordingOf(store, match.Recording, common.Genres), releases));
        }
        return new ResultsAnswer(results, Answers.LicensesFor(store, common.Genres, common.Covers));
    }

    /// <summary>Scores to four places: more says nothing.</summary>
    private static double Score(float score) => Math.Round(score, 4);
}
