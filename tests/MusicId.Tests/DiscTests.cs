using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.Tests;

/// <summary>Finding a CD by its disc ID or its table of contents: the disc ID itself, the build's discs.bin and
/// toc-index.bin from the made-up export, and <c>GET /v1/disc/{discid}</c> and <c>POST /v1/disc</c>.</summary>
public sealed class DiscTests : IAsyncLifetime
{
    /// <summary>The made-up export's disc: First Album's disc 1 and Best Of Ada Band, 214 and 200 seconds.</summary>
    private const string Disc = "aVnMw44UmSVZmGT.aPAXe.3uJAY-";
    private static readonly Toc DiscToc = new(1, 2, 31200, [150, 16200]);

    private readonly WorkFolder folder = new();
    private readonly List<WebApplication> apps = [];
    private readonly List<MusicBrainzStore> stores = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var app in apps) await app.DisposeAsync();
        foreach (var store in stores) store.Dispose();
        folder.Dispose();
    }

    [Fact]
    public void A_disc_ID_is_the_one_MusicBrainz_gives_its_table_of_contents()
    {
        // A row of MusicBrainz's own cdtoc table (export 20261205-002220, CC0): its disc ID and table of contents.
        var toc = new Toc(1, 9, 252000, [150, 31615, 67600, 87137, 108242, 127110, 142910, 166340, 231445]);
        Assert.Equal("gtWBI_F_fQFSSRt8nVChAVFaT_A-", DiscId.Of(toc));
        Assert.Equal(Disc, DiscId.Of(DiscToc));

        Assert.True(DiscId.TryParse("gtWBI_F_fQFSSRt8nVChAVFaT_A-", out var key));
        Assert.Equal("gtWBI_F_fQFSSRt8nVChAVFaT_A-", DiscId.Text(key));
        Assert.True(DiscId.TryParse("gtWBI_F_fQFSSRt8nVChAVFaT_A-"u8, out var fromBytes));
        Assert.Equal(key, fromBytes);
        foreach (var bad in new[] { "", "not-a-disc-id", "gtWBI_F_fQFSSRt8nVChAVFaT_A", "gtWBI_F_fQFSSRt8nVChAVFaT_A=", "gtWBI_F_fQFSSRt8nVChAVFaT+A-", "AAAAAAAAAAAAAAAAAAAAAAAAAAA-" })
            Assert.False(DiscId.TryParse(bad, out _), bad);
    }

    [Fact]
    public void A_table_of_contents_is_checked_and_gives_each_tracks_length()
    {
        Assert.Null(Toc.TryRead([1, 2, 31200, 150, 16200], out var toc));
        Assert.Equal([214000L, 200000L], toc!.Lengths());
        Assert.Contains("at least 4", Toc.TryRead([1, 1, 100], out _));
        Assert.Contains("from 1 to 99", Toc.TryRead([0, 1, 31200, 150], out _));
        Assert.Contains("from 1 to 99", Toc.TryRead([3, 2, 31200, 150], out _));
        Assert.Contains("needs 5 numbers", Toc.TryRead([1, 2, 31200, 150], out _));
        Assert.Contains("go up", Toc.TryRead([1, 2, 31200, 16200, 150], out _));
        Assert.Contains("lead-out", Toc.TryRead([1, 2, 16000, 150, 16200], out _));
        Assert.Contains("lead-out", Toc.TryRead([1, 1, Toc.MaxLeadout + 1, 150], out _));
        // A disc whose audio starts at track 2 (track 1 is data) has a table of contents from 2.
        Assert.Null(Toc.TryRead([2, 3, 31200, 150, 16200], out var later));
        Assert.Equal(2, later!.Count);
    }

    [Fact]
    public void The_build_keeps_each_disc_ID_with_its_mediums()
    {
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        Assert.Equal(2, store.Manifest.DiscIds); // the unreadable disc ID's link is left out
        Assert.True(DiscId.TryParse(Disc, out var key));
        var releases = new List<string>();
        foreach (var entry in store.MediumsWithDisc(key)) releases.Add(store.ReleaseMbid((int)store.Medium(entry.Medium).Release).ToString());
        Assert.Equal(["22222222-0000-4000-8000-000000000100", "22222222-0000-4000-8000-000000000101"], releases.Order());
        Assert.True(DiscId.TryParse("gtWBI_F_fQFSSRt8nVChAVFaT_A-", out var other));
        Assert.True(store.MediumsWithDisc(other).IsEmpty);

        // Only CD mediums (or of no known format) with every track's length: Live Bootleg (230 s, no format).
        Assert.Equal(1, store.Manifest.TocMediums);
        Assert.Equal(1, store.MediumsOfLength(1, 229_000, 231_000).Length);
        Assert.True(store.MediumsOfLength(1, 231_001, 300_000).IsEmpty);
        Assert.True(store.MediumsOfLength(2, 0, uint.MaxValue).IsEmpty);
    }

    [Fact]
    public void A_data_track_isnt_counted_by_the_track_length_index()
    {
        // First Album's disc 1 with Song Two's length known, and a third track that's data.
        using var store = FakeDump.Build(Path.Combine(folder.Path, "build"), change: (name, text) => name switch
        {
            "mbdump/track" => WithLength(text) + "9006\t77777777-0000-4000-8000-000000009006\t5001\t1000\t3\t3\tData\t2\t60000\t0\t2021-02-21 00:00:00+00\tt\n",
            "mbdump/medium" => text.Replace("1000\t100\t1\t1\t\t0\t2026-01-01 00:00:00+00\t2\t", "1000\t100\t1\t1\t\t0\t2026-01-01 00:00:00+00\t3\t"),
            _ => text,
        });
        var found = store.MediumsOfLength(2, 413_000, 415_000);
        Assert.Equal(1, found.Length);
        Assert.Equal(414_000u, found[0].Length);
    }

    [Fact]
    public async Task A_disc_ID_finds_its_releases_the_most_likely_first()
    {
        var http = await StartAsync();
        var (code, json, _) = await SendAsync(http, HttpMethod.Get, "/v1/disc/" + Disc);
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal(Disc, json.GetProperty("discid").GetString());
        var results = json.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.All(results.EnumerateArray(), r =>
        {
            Assert.Equal(1, r.GetProperty("score").GetDouble());
            Assert.Equal("discid", r.GetProperty("by").GetString());
        });
        // First Album (1997, an album) before Best Of Ada Band (2005, a compilation).
        var release = results[0].GetProperty("release");
        Assert.Equal("22222222-0000-4000-8000-000000000100", release.GetProperty("mbid").GetString());
        Assert.Equal(1, release.GetProperty("medium").GetProperty("position").GetInt32());
        Assert.Equal(2, release.GetProperty("medium").GetProperty("count").GetInt32());
        Assert.False(release.TryGetProperty("track", out _));
        Assert.Equal(2, release.GetProperty("media").GetArrayLength());
        Assert.Equal("Song One", release.GetProperty("media")[0].GetProperty("track_list")[0].GetProperty("title").GetString());
        Assert.Equal("0123456789012", release.GetProperty("barcode").GetString());
        Assert.True(release.GetProperty("cover").GetProperty("front").GetBoolean());
        Assert.Equal("22222222-0000-4000-8000-000000000101", results[1].GetProperty("release").GetProperty("mbid").GetString());
        Assert.Equal("CC0-1.0", json.GetProperty("licenses").GetProperty("musicbrainz").GetString());

        var (_, one, _) = await SendAsync(http, HttpMethod.Get, "/v1/disc/" + Disc + "?limit=1&genres=false&covers=false");
        Assert.Equal(1, one.GetProperty("results").GetArrayLength());
        Assert.False(one.GetProperty("licenses").TryGetProperty("genres", out _));
        Assert.False(one.GetProperty("results")[0].GetProperty("release").GetProperty("cover").TryGetProperty("front", out _));

        // A disc ID MusicBrainz doesn't have is an answer too: no results.
        var (unknown, none, _) = await SendAsync(http, HttpMethod.Get, "/v1/disc/gtWBI_F_fQFSSRt8nVChAVFaT_A-");
        Assert.Equal(HttpStatusCode.OK, unknown);
        Assert.Equal(0, none.GetProperty("results").GetArrayLength());

        var (_, status, _) = await SendAsync(http, HttpMethod.Get, "/v1/status");
        Assert.Equal(2, status.GetProperty("data").GetProperty("musicbrainz").GetProperty("disc_ids").GetInt64());
    }

    [Fact]
    public async Task A_table_of_contents_finds_the_disc_by_its_ID_or_else_by_its_tracks_lengths()
    {
        var http = await StartAsync(change: (name, text) => name == "mbdump/track" ? WithLength(text) : text);

        // Its disc ID is in MusicBrainz: the same as asking by the ID, as an array or as MusicBrainz's own string.
        foreach (var toc in new[] { "[1, 2, 31200, 150, 16200]", "\"1 2 31200 150 16200\"", "\"1+2+31200+150+16200\"" })
        {
            var (code, json, _) = await SendAsync(http, HttpMethod.Post, "/v1/disc", $$"""{ "toc": {{toc}} }""");
            Assert.Equal(HttpStatusCode.OK, code);
            Assert.Equal(Disc, json.GetProperty("discid").GetString());
            Assert.Equal(2, json.GetProperty("results").GetArrayLength());
            Assert.Equal("discid", json.GetProperty("results")[0].GetProperty("by").GetString());
        }

        // Another pressing, 30 sectors later, whose disc ID MusicBrainz doesn't have: First Album's disc 1, by its
        // tracks' lengths (214.4 s and 200 s against 214 s and 200 s).
        var (_, near, _) = await SendAsync(http, HttpMethod.Post, "/v1/disc", """{ "toc": [1, 2, 31230, 150, 16230] }""");
        Assert.Equal("lXlVAE9NGlcQaOaoka4EQRwstkY-", near.GetProperty("discid").GetString());
        var result = Assert.Single(near.GetProperty("results").EnumerateArray());
        Assert.Equal("toc", result.GetProperty("by").GetString());
        Assert.Equal(0.9333, result.GetProperty("score").GetDouble());
        Assert.Equal("22222222-0000-4000-8000-000000000100", result.GetProperty("release").GetProperty("mbid").GetString());
        Assert.Equal(1, result.GetProperty("release").GetProperty("medium").GetProperty("position").GetInt32());

        // A track more than 3 seconds off isn't the same disc.
        var (_, far, _) = await SendAsync(http, HttpMethod.Post, "/v1/disc", """{ "toc": [1, 2, 31500, 150, 16200] }""");
        Assert.Equal(0, far.GetProperty("results").GetArrayLength());
    }

    [Theory]
    [InlineData("{}", "toc is missing")]
    [InlineData("""{ "toc": 5 }""", "toc is an array")]
    [InlineData("""{ "toc": [1, 2, "x"] }""", "whole numbers")]
    [InlineData("""{ "toc": "1 2 x" }""", "separated by spaces")]
    [InlineData("""{ "toc": [1, 2, 31200, 150] }""", "needs 5 numbers")]
    [InlineData("""{ "toc": [1, 2, 31200, 150, 16200], "limit": 0 }""", "limit is a whole number from 1 to 100")]
    [InlineData("""{ "toc": [1, 2, 31200, 150, 16200], "genres": "yes" }""", "genres is true or false")]
    public async Task A_table_of_contents_that_isnt_one_says_why(string body, string reason)
    {
        var http = await StartAsync();
        var (code, json, _) = await SendAsync(http, HttpMethod.Post, "/v1/disc", body);
        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Contains(reason, json.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Disc_lookups_take_a_disc_ID_and_wait_for_the_MusicBrainz_data()
    {
        var empty = await StartAsync(built: false);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(empty, HttpMethod.Get, "/v1/disc/" + Disc)).Code);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(empty, HttpMethod.Post, "/v1/disc", """{ "toc": [1, 1, 300, 150] }""")).Code);

        var http = await StartAsync();
        var (bad, json, _) = await SendAsync(http, HttpMethod.Get, "/v1/disc/not-a-disc-id");
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Contains("disc ID", json.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(http, HttpMethod.Get, "/v1/disc/" + Disc + "?limit=101")).Code);
        var (wrong, _, response) = await SendAsync(http, HttpMethod.Get, "/v1/disc");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrong);
        Assert.Contains("POST", response.Content.Headers.Allow);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await SendAsync(http, HttpMethod.Post, "/v1/disc/" + Disc, "{}")).Code);
    }

    /// <summary>Gives Song Two on First Album's disc 1 a length, 200 s, so that every track of that disc has one.</summary>
    private static string WithLength(string tracks) => string.Join("\n", tracks.Split('\n').Select(line =>
        line.StartsWith("9002\t", StringComparison.Ordinal) ? line.Replace("\t2\t\\N\t0\t", "\t2\t200000\t0\t") : line));

    private async Task<HttpClient> StartAsync(bool built = true, Func<string, string, string?>? change = null)
    {
        var state = new ServerState();
        if (built)
        {
            var store = FakeDump.Build(Path.Combine(folder.Path, "build-" + apps.Count), change: change);
            state = new ServerState
            {
                MusicBrainz = store,
                Data = new DataStatus(false, new MusicBrainzData(FakeDump.Export, store.RecordingCount, store.ReleaseCount, store.Manifest.DiscIds), null,
                    DateTimeOffset.UnixEpoch, false, null, null),
            };
        }
        var settings = new Settings { DataFolder = folder.Path, Listen = "127.0.0.1:0" };
        var app = ApiServer.Build(settings, state, LogTo.None);
        apps.Add(app);
        if (state.MusicBrainz is { } opened) stores.Add(opened);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    private static async Task<(HttpStatusCode Code, JsonElement Json, HttpResponseMessage Response)> SendAsync(HttpClient http, HttpMethod method, string path, string? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), response);
    }
}
