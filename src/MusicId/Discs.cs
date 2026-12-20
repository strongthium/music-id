using System.Text.Json;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId;

/// <summary>
/// <c>GET /v1/disc/{discid}</c> and <c>POST /v1/disc</c>: the releases a CD is, from its disc ID or its table of
/// contents. A disc ID MusicBrainz has answers its mediums; a table of contents whose disc ID MusicBrainz doesn't have
/// answers the CD mediums whose tracks are the same lengths, within a few seconds each.
/// </summary>
internal static class Discs
{
    public const int DefaultLimit = 25;
    public const int MaxLimit = 100;

    /// <summary>How far a track's length can be from the disc's and still match, in milliseconds: MusicBrainz's lengths
    /// for discs without a disc ID are often typed in, to the second, and pressings differ by a few sectors.</summary>
    public const int Tolerance = 3000;

    public sealed record DiscRequest(DiscKey? Disc, Toc? Toc, int Limit, bool Genres, bool Covers);

    /// <summary>A release the disc is, with <see cref="Answers.Release.Medium"/> the disc it is of that release and the
    /// release's whole track list. <see cref="By"/> is <c>discid</c> (score 1) or <c>toc</c> (by track lengths, below 1).</summary>
    public sealed record DiscResult(double Score, string By, Answers.Release Release);

    public sealed record DiscAnswer(string Discid, IReadOnlyList<DiscResult> Results, Answers.Licenses Licenses);

    // ---- Reading requests ----

    /// <summary>A disc ID in the path, with the query's options.</summary>
    public static string? ReadDiscId(string text, Microsoft.AspNetCore.Http.IQueryCollection query, out DiscRequest? request)
    {
        request = null;
        if (!DiscId.TryParse(text, out var key)) return "that isn't a MusicBrainz disc ID: 28 characters of letters, digits, '.' and '_', ending in '-'";
        bool genres = true, covers = true;
        var limit = DefaultLimit;
        if (query.TryGetValue("genres", out var g) && !bool.TryParse(g.ToString(), out genres)) return "genres is true or false";
        if (query.TryGetValue("covers", out var c) && !bool.TryParse(c.ToString(), out covers)) return "covers is true or false";
        if (query.TryGetValue("limit", out var l) && (!int.TryParse(l.ToString(), out limit) || limit is < 1 or > MaxLimit))
            return $"limit is a whole number from 1 to {MaxLimit}";
        request = new DiscRequest(key, null, limit, genres, covers);
        return null;
    }

    /// <summary>A table of contents, as numbers (first track, last track, lead-out, then each track's start) in an array
    /// or in a string separated by spaces or '+', as MusicBrainz's own <c>toc</c> is.</summary>
    public static string? ReadToc(JsonElement body, out DiscRequest? request)
    {
        request = null;
        if (!body.TryGetProperty("toc", out var value) || value.ValueKind == JsonValueKind.Null)
            return "toc is missing: the first track, the last, the lead-out and each track's start, in sectors";
        var numbers = new List<long>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var number in value.EnumerateArray())
            {
                if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt64(out var n)) return "toc is an array of whole numbers";
                numbers.Add(n);
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            foreach (var part in value.GetString()!.Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!long.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
                    return "toc is whole numbers separated by spaces or '+'";
                numbers.Add(n);
            }
        }
        else return "toc is an array of whole numbers, or a string of them";
        if (numbers.Count > 102) return "toc has at most 102 numbers: a CD has at most 99 tracks";
        if (Toc.TryRead(numbers, out var toc) is { } problem) return problem;

        bool genres = true, covers = true;
        var limit = DefaultLimit;
        foreach (var (name, set) in new (string, Action<bool>)[] { ("genres", v => genres = v), ("covers", v => covers = v) })
        {
            if (!body.TryGetProperty(name, out var flag) || flag.ValueKind == JsonValueKind.Null) continue;
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return $"{name} is true or false";
            set(flag.GetBoolean());
        }
        if (body.TryGetProperty("limit", out var l) && l.ValueKind != JsonValueKind.Null
            && (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out limit) || limit is < 1 or > MaxLimit))
            return $"limit is a whole number from 1 to {MaxLimit}";
        DiscId.TryParse(DiscId.Of(toc!), out var key);
        request = new DiscRequest(key, toc, limit, genres, covers);
        return null;
    }

    // ---- Answering ----

    public static DiscAnswer Find(MusicBrainzStore store, DiscRequest request)
    {
        var rank = Answers.Ranking(store);
        var results = new List<DiscResult>();

        // The disc ID: every medium MusicBrainz ties it to, the most likely release first.
        var exact = new List<uint>();
        if (request.Disc is { } key)
            foreach (var entry in store.MediumsWithDisc(key)) exact.Add(entry.Medium);
        foreach (var medium in exact.Distinct().OrderBy(m => rank(store.Medium(m).Release)).ThenBy(m => m).Take(request.Limit))
            results.Add(new DiscResult(1, "discid", ReleaseFor(store, medium, request)));

        // Only when MusicBrainz doesn't have the disc ID: CD mediums whose tracks are the lengths of the disc's.
        if (results.Count == 0 && request.Toc is { } toc)
        {
            var lengths = toc.Lengths();
            var total = lengths.Sum();
            var slack = (long)Tolerance * lengths.Length;
            var least = (uint)Math.Clamp(total - slack, 0, uint.MaxValue);
            var most = (uint)Math.Clamp(total + slack, 0, uint.MaxValue);
            var found = new List<(double Score, uint Medium)>();
            foreach (var entry in store.MediumsOfLength((uint)lengths.Length, least, most))
                if (Closeness(store, entry.Medium, lengths) is { } score) found.Add((score, entry.Medium));
            foreach (var (score, medium) in found.OrderByDescending(f => f.Score).ThenBy(f => rank(store.Medium(f.Medium).Release)).ThenBy(f => f.Medium).Take(request.Limit))
                results.Add(new DiscResult(score, "toc", ReleaseFor(store, medium, request)));
        }

        var discid = request.Disc is { } k ? DiscId.Text(k) : "";
        return new DiscAnswer(discid, results, Answers.LicensesFor(store, request.Genres, request.Covers));
    }

    private static Answers.Release ReleaseFor(MusicBrainzStore store, uint medium, DiscRequest request) =>
        Answers.ReleaseOf(store, (int)store.Medium(medium).Release, track: null, request.Genres, request.Covers, wholeTrackList: true, medium: medium);

    /// <summary>How close a medium's audio tracks are to the disc's lengths: 1 less the average difference over the
    /// tolerance, at most 0.9999 (only a disc ID is sure); null when a track is further off than the tolerance.</summary>
    private static double? Closeness(MusicBrainzStore store, uint medium, long[] lengths)
    {
        var (first, count) = store.MediumTracks(medium);
        long off = 0;
        var at = 0;
        for (var t = first; t < first + count; t++)
        {
            ref readonly var track = ref store.Track(t);
            // The index counts only audio tracks; a data track is the one whose place the disc's lengths don't have.
            if (at == lengths.Length) break;
            var difference = Math.Abs(track.Length - lengths[at]);
            if (difference > Tolerance)
            {
                // Perhaps a data track: skip it, as the index did, if what's left still lines up.
                if (count - (t - first) > lengths.Length - at) continue;
                return null;
            }
            off += difference;
            at++;
        }
        if (at != lengths.Length) return null;
        return Math.Min(0.9999, Math.Round(1 - (double)off / lengths.Length / Tolerance, 4));
    }
}
