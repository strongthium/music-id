using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

namespace Strongthium.MusicId.Tests;

/// <summary>The API on a real Kestrel, on a free port of 127.0.0.1: the status, the answers before there's any data,
/// errors, and the key.</summary>
public sealed class ServerTests : IAsyncLifetime
{
    private const string Key = "test-key-0123456789";
    private readonly WorkFolder folder = new();
    private readonly List<WebApplication> apps = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var app in apps) await app.DisposeAsync();
        folder.Dispose();
    }

    private async Task<HttpClient> StartAsync(ServerState? state = null, string? key = null)
    {
        var settings = new Settings { DataFolder = folder.Path, Listen = "127.0.0.1:0", Key = key };
        var app = ApiServer.Build(settings, state ?? new ServerState(), LogTo.None);
        apps.Add(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    private static async Task<(HttpStatusCode Code, JsonElement Json, HttpResponseMessage Response)> SendAsync(HttpClient http, HttpMethod method, string path, string? body = null, string? key = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (key is not null) request.Headers.Add("X-Api-Key", key);
        var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.StartsWith("application/json", response.Content.Headers.ContentType?.ToString());
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), response);
    }

    [Fact]
    public void Submitted_tags_leave_out_what_wasnt_sent()
    {
        var tags = new AcoustId.SubmittedTags(" Song ", "Ada Band", "First Album", "", 3, 0, 1997) { Submissions = 4 };
        var json = System.Text.Json.JsonSerializer.Serialize(new Lookups.Result(0.9, "fingerprint", "aaaaaaaa-0000-4000-8000-000000000001", null, [],
            Lookups.Submitted.From(tags)), Api.Json);
        Assert.Contains("\"submitted\":{\"title\":\"Song\",\"artist\":\"AdaBand\",\"album\":\"FirstAlbum\",\"track\":3,\"year\":1997,\"submissions\":4}", json.Replace(" ", "").Replace("\n", "").Replace("\r", ""));
        Assert.DoesNotContain("album_artist", json);
        Assert.DoesNotContain("\"submitted\"", System.Text.Json.JsonSerializer.Serialize(new Lookups.Result(0.9, "fingerprint", null, null, []), Api.Json));
    }
    [Fact]
    public async Task Status_before_the_first_build_says_not_ready_and_gives_the_licenses()
    {
        var http = await StartAsync();
        var (code, json, _) = await SendAsync(http, HttpMethod.Get, "/v1/status");

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal(Updater.RunningVersion.ToString(4), json.GetProperty("version").GetString());
        Assert.False(json.GetProperty("ready").GetBoolean());
        var data = json.GetProperty("data");
        Assert.False(data.GetProperty("refreshing").GetBoolean());
        foreach (var missing in new[] { "musicbrainz", "acoustid", "built", "last_refresh" }) Assert.False(data.TryGetProperty(missing, out _), missing);
        Assert.Equal("waiting", data.GetProperty("build").GetProperty("stage").GetString());

        var sources = json.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(["MusicBrainz", "MusicBrainz tags and genres", "AcoustID"], sources.Take(3).Select(source => source.GetProperty("name").GetString()));
        Assert.Equal(["CC0-1.0", "CC-BY-NC-SA-3.0", "CC-BY-SA-3.0"], sources.Take(3).Select(source => source.GetProperty("license").GetString()));
        Assert.All(sources, source =>
        {
            Assert.False(string.IsNullOrEmpty(source.GetProperty("credit").GetString()));
            Assert.StartsWith("https://", source.GetProperty("url").GetString());
        });
        Assert.False(json.GetProperty("update").TryGetProperty("available", out _));
    }

    [Fact]
    public async Task Status_once_built_has_every_field_of_the_contract()
    {
        var at = new DateTimeOffset(2026, 12, 6, 3, 12, 0, TimeSpan.Zero);
        var state = new ServerState
        {
            Data = new DataStatus(true, new MusicBrainzData("20261202-001001", 5, 7), new AcoustIdData(new DateOnly(2026, 12, 5), 9), at, false, new RefreshOutcome(at, true, ""), null),
            UpdateAvailable = new Version(1, 0, 0, 3),
        };
        var http = await StartAsync(state);
        var (_, json, _) = await SendAsync(http, HttpMethod.Get, "/v1/status");

        Assert.True(json.GetProperty("ready").GetBoolean());
        var data = json.GetProperty("data");
        Assert.Equal("20261202-001001", data.GetProperty("musicbrainz").GetProperty("export").GetString());
        Assert.Equal(5, data.GetProperty("musicbrainz").GetProperty("recordings").GetInt64());
        Assert.Equal(7, data.GetProperty("musicbrainz").GetProperty("releases").GetInt64());
        Assert.Equal("2026-12-05", data.GetProperty("acoustid").GetProperty("through").GetString());
        Assert.Equal(9, data.GetProperty("acoustid").GetProperty("fingerprints").GetInt64());
        Assert.Equal("2026-12-06T03:12:00Z", data.GetProperty("built").GetString());
        Assert.False(data.GetProperty("refreshing").GetBoolean());
        var last = data.GetProperty("last_refresh");
        Assert.Equal("2026-12-06T03:12:00Z", last.GetProperty("at").GetString());
        Assert.True(last.GetProperty("ok").GetBoolean());
        Assert.Equal("", last.GetProperty("message").GetString());
        Assert.False(data.TryGetProperty("build", out _));
        Assert.Equal("1.0.0.3", json.GetProperty("update").GetProperty("available").GetString());
    }

    /// <summary>Both built: the made-up MusicBrainz export (with SearchTests' extra songs), and the made-up AcoustID days,
    /// whose links name its recordings. AcoustID track 1 (with track 2 merged into it) links Song One, submitted 3 times,
    /// and Song Two, once.</summary>
    private (ServerState State, Action Close) BothBuilt()
    {
        var store = FakeDump.Build(Path.Combine(folder.Path, "mb"), change: SearchTests.MoreSongs);
        var downloads = Path.Combine(folder.Path, "downloads");
        var data = Path.Combine(folder.Path, "data");
        AcoustIdTests.WriteDays(downloads, 3, new Dictionary<Guid, Guid> { [AcoustIdTests.RecordingA] = SongOne, [AcoustIdTests.RecordingB] = SongTwo });
        var index = AcoustId.AcoustIdFolder.Build(data, downloads, null, TestContext.Current.CancellationToken);
        var acoustId = new AcoustId.AcoustIdStore(index!, AcoustId.AcoustIdFolder.ArchiveFolder(data));
        var state = new ServerState
        {
            MusicBrainz = store,
            AcoustId = acoustId,
            Data = new DataStatus(true, new MusicBrainzData(FakeDump.Export, store.RecordingCount, store.ReleaseCount),
                new AcoustIdData(acoustId.Manifest.Through, acoustId.Manifest.Fingerprints), DateTimeOffset.UnixEpoch, false, null, null),
        };
        return (state, () =>
        {
            acoustId.Dispose();
            store.Dispose();
        });
    }

    private static readonly Guid SongOne = Guid.Parse("11111111-0000-4000-8000-000000005000");
    private static readonly Guid SongTwo = Guid.Parse("11111111-0000-4000-8000-000000005001");

    private static string Body(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task A_fingerprint_finds_its_AcoustID_and_the_recordings_it_links_to()
    {
        var (state, close) = BothBuilt();
        try
        {
            var http = await StartAsync(state);
            var (_, status, _) = await SendAsync(http, HttpMethod.Get, "/v1/status");
            Assert.True(status.GetProperty("ready").GetBoolean());
            Assert.Equal("2011-08-21", status.GetProperty("data").GetProperty("acoustid").GetProperty("through").GetString());

            // A noisy copy of track 2's fingerprint: track 2 was merged into track 1.
            var song = AcoustIdTests.Noisy(AcoustIdTests.Song(200, 700), 11);
            var fingerprint = AcoustId.Chromaprint.Encode(song);
            var (code, json, _) = await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint, duration = 180 }));
            Assert.Equal(HttpStatusCode.OK, code);
            var results = json.GetProperty("results");
            Assert.Equal(2, results.GetArrayLength());
            var first = results[0];
            Assert.Equal("fingerprint", first.GetProperty("by").GetString());
            Assert.Equal(AcoustIdTests.Track1.ToString(), first.GetProperty("acoustid").GetString());
            Assert.InRange(first.GetProperty("score").GetDouble(), 0.8, 0.9999);
            Assert.Equal(SongOne.ToString(), first.GetProperty("recording").GetProperty("mbid").GetString());   // submitted more often
            Assert.Equal("Ada Band", first.GetProperty("recording").GetProperty("artists")[0].GetProperty("name").GetString());
            Assert.Equal("22222222-0000-4000-8000-000000000100", first.GetProperty("releases")[0].GetProperty("mbid").GetString());
            Assert.Equal(SongTwo.ToString(), results[1].GetProperty("recording").GetProperty("mbid").GetString());
            Assert.Equal(first.GetProperty("score").GetDouble(), results[1].GetProperty("score").GetDouble());
            var licenses = json.GetProperty("licenses");
            Assert.Equal("CC0-1.0", licenses.GetProperty("musicbrainz").GetString());
            Assert.Equal("CC-BY-NC-SA-3.0", licenses.GetProperty("genres").GetString());
            Assert.Equal("CC-BY-SA-3.0", licenses.GetProperty("acoustid").GetString());

            // The same as 32-bit integers; signed or not, as clients write them.
            var raw = song.Select((value, i) => i % 2 == 0 ? (long)unchecked((int)value) : value).ToArray();
            var (_, same, _) = await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint_raw = raw, duration = 180 }));
            Assert.Equal(json.GetProperty("results").ToString(), same.GetProperty("results").ToString());

            // Options: the limit, no genres, no releases, and the length check.
            var (_, one, _) = await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint, duration = 180, limit = 1, genres = false, covers = false, releases = 0 }));
            var only = Assert.Single(one.GetProperty("results").EnumerateArray());
            Assert.Equal(0, only.GetProperty("releases").GetArrayLength());
            Assert.False(only.GetProperty("recording").TryGetProperty("genres", out _));
            Assert.False(one.GetProperty("licenses").TryGetProperty("genres", out _));
            Assert.False(one.GetProperty("licenses").TryGetProperty("cover", out _));
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint, covers = "yes" }))).Code);
            Assert.Equal(0, (await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint, duration = 400 }))).Json.GetProperty("results").GetArrayLength());
            Assert.Equal(2, (await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint }))).Json.GetProperty("results").GetArrayLength());

            // A song that isn't there.
            var (nothingCode, nothing, _) = await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint = AcoustId.Chromaprint.Encode(AcoustIdTests.Song(600, 900)) }));
            Assert.Equal(HttpStatusCode.OK, nothingCode);
            Assert.Equal(0, nothing.GetProperty("results").GetArrayLength());

            // AcoustIDs with no recording in MusicBrainz, one whose link was disabled and one that never had a link:
            // the AcoustID alone.
            foreach (var (unlinked, track) in new[] { (AcoustIdTests.Song(300, 900), AcoustIdTests.Track3), (AcoustIdTests.Song(400, 900), AcoustIdTests.Track4) })
            {
                var (aloneCode, alone, _) = await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint = AcoustId.Chromaprint.Encode(unlinked) }));
                Assert.Equal(HttpStatusCode.OK, aloneCode);
                var result = Assert.Single(alone.GetProperty("results").EnumerateArray());
                Assert.Equal(track.ToString(), result.GetProperty("acoustid").GetString());
                Assert.Equal(1.0, result.GetProperty("score").GetDouble());
                Assert.False(result.TryGetProperty("recording", out _));
                Assert.Equal(0, result.GetProperty("releases").GetArrayLength());
                Assert.Equal("CC-BY-SA-3.0", alone.GetProperty("licenses").GetProperty("acoustid").GetString());
            }
        }
        finally
        {
            close();
        }
    }

    [Fact]
    public async Task Text_finds_recordings_and_albums()
    {
        var (state, close) = BothBuilt();
        try
        {
            var http = await StartAsync(state);
            var (code, json, _) = await SendAsync(http, HttpMethod.Post, "/v1/search", Body(new { artist = "Ada Band", title = "Song One", duration = 215 }));
            Assert.Equal(HttpStatusCode.OK, code);
            var first = json.GetProperty("results")[0];
            Assert.Equal("text", first.GetProperty("by").GetString());
            Assert.Equal(1.0, first.GetProperty("score").GetDouble());
            Assert.False(first.TryGetProperty("acoustid", out _));
            Assert.Equal(SongOne.ToString(), first.GetProperty("recording").GetProperty("mbid").GetString());
            Assert.False(json.GetProperty("licenses").TryGetProperty("acoustid", out _));
            Assert.Equal("CC-BY-NC-SA-3.0", json.GetProperty("licenses").GetProperty("genres").GetString());

            // The album asked for comes first among the releases.
            var (_, live, _) = await SendAsync(http, HttpMethod.Post, "/v1/search", Body(new { artist = "Ada Band", title = "Song One", album = "Live Bootleg" }));
            var release = live.GetProperty("results")[0].GetProperty("releases")[0];
            Assert.Equal("22222222-0000-4000-8000-000000000102", release.GetProperty("mbid").GetString());
            Assert.Equal("Song One (live)", release.GetProperty("track").GetProperty("title").GetString());

            // An album alone: the release, with its whole track list, and no recording.
            var (_, album, _) = await SendAsync(http, HttpMethod.Post, "/v1/search", Body(new { artist = "Ada Band", album = "First Album" }));
            var albumResult = Assert.Single(album.GetProperty("results").EnumerateArray());
            Assert.False(albumResult.TryGetProperty("recording", out _));
            var albumRelease = Assert.Single(albumResult.GetProperty("releases").EnumerateArray());
            Assert.Equal("22222222-0000-4000-8000-000000000100", albumRelease.GetProperty("mbid").GetString());
            Assert.Equal(2, albumRelease.GetProperty("media").GetArrayLength());

            var (_, none, _) = await SendAsync(http, HttpMethod.Post, "/v1/search", Body(new { title = "Not A Song" }));
            Assert.Equal(0, none.GetProperty("results").GetArrayLength());
        }
        finally
        {
            close();
        }
    }

    [Fact]
    public async Task A_refresh_can_be_asked_for()
    {
        var state = new ServerState();
        var http = await StartAsync(state);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(http, HttpMethod.Post, "/v1/refresh")).Code);   // nothing keeping the data yet

        var asked = 0;
        state.RefreshNow = () => asked++;
        var (code, json, _) = await SendAsync(http, HttpMethod.Post, "/v1/refresh");
        Assert.Equal(HttpStatusCode.Accepted, code);
        Assert.True(json.GetProperty("refreshing").GetBoolean());
        Assert.Equal(1, asked);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await SendAsync(http, HttpMethod.Get, "/v1/refresh")).Code);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Search_answers_once_MusicBrainz_is_built_and_lookup_waits_for_AcoustID()
    {
        var store = FakeDump.Build(Path.Combine(folder.Path, "mb"));
        try
        {
            var http = await StartAsync(new ServerState { MusicBrainz = store });
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(http, HttpMethod.Post, "/v1/search", Body(new { title = "Song One" }))).Code);
            var (code, json, response) = await SendAsync(http, HttpMethod.Post, "/v1/lookup", Body(new { fingerprint = AcoustId.Chromaprint.Encode(AcoustIdTests.Song(1, 900)) }));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, code);
            Assert.StartsWith("not ready", json.GetProperty("error").GetString());
            Assert.NotNull(response.Headers.RetryAfter);
        }
        finally
        {
            store.Dispose();
        }
    }

    [Fact]
    public async Task A_request_over_64_KB_is_413_saying_so()
    {
        var store = FakeDump.Build(Path.Combine(folder.Path, "mb"));
        try
        {
            var http = await StartAsync(new ServerState { MusicBrainz = store });
            var (code, json, _) = await SendAsync(http, HttpMethod.Post, "/v1/search", Body(new { title = new string('a', ApiServer.MaxRequestBytes) }));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, code);
            Assert.Equal("the request is too big: at most 64 KB", json.GetProperty("error").GetString());
        }
        finally
        {
            store.Dispose();
        }
    }

    public static TheoryData<string, string, string> BadRequests => new()
    {
        { "/v1/lookup", "{", "isn't JSON" },
        { "/v1/lookup", "[1, 2]", "a JSON object" },
        { "/v1/lookup", "{}", "fingerprint is missing" },
        { "/v1/lookup", """{ "fingerprint": "AQAAAQE", "fingerprint_raw": [1] }""", "not both" },
        { "/v1/lookup", """{ "fingerprint": 5 }""", "fingerprint is a string" },
        { "/v1/lookup", """{ "fingerprint": "AQ____" }""", "isn't a Chromaprint fingerprint" },
        { "/v1/lookup", """{ "fingerprint": "not base64!" }""", "isn't a Chromaprint fingerprint" },
        { "/v1/lookup", """{ "fingerprint": "AgAAAQE" }""", "algorithm 2" },
        { "/v1/lookup", """{ "fingerprint": "AQAAAA" }""", "no values" },
        { "/v1/lookup", """{ "fingerprint_raw": [1, "x"] }""", "32-bit integers" },
        { "/v1/lookup", """{ "fingerprint_raw": [4294967296] }""", "32-bit integers" },
        { "/v1/lookup", """{ "fingerprint_raw": [1.5] }""", "32-bit integers" },
        { "/v1/lookup", """{ "fingerprint_raw": [1], "duration": 0 }""", "duration is the song's length" },
        { "/v1/lookup", """{ "fingerprint_raw": [1], "duration": "215" }""", "duration is the song's length" },
        { "/v1/lookup", """{ "fingerprint_raw": [1], "limit": 0 }""", "limit is a whole number from 1 to 25" },
        { "/v1/lookup", """{ "fingerprint_raw": [1], "limit": 2.5 }""", "limit is a whole number" },
        { "/v1/lookup", """{ "fingerprint_raw": [1], "releases": 101 }""", "releases is a whole number from 0 to 100" },
        { "/v1/lookup", """{ "fingerprint_raw": [1], "genres": "yes" }""", "genres is true or false" },
        { "/v1/search", "{}", "give a title or an album" },
        { "/v1/search", """{ "artist": "Ada Band" }""", "give a title or an album" },
        { "/v1/search", """{ "title": "  " }""", "give a title or an album" },
        { "/v1/search", """{ "title": 5 }""", "title is a string" },
        { "/v1/search", "{ \"album\": \"" + new string('a', 1001) + "\" }", "album is at most 1000 characters" },
        { "/v1/search", """{ "title": "Song One", "duration": -3 }""", "duration is the song's length" },
    };

    [Theory]
    [MemberData(nameof(BadRequests))]
    public async Task A_request_that_cant_be_answered_says_why(string path, string body, string reason)
    {
        var (state, close) = BothBuilt();
        try
        {
            var http = await StartAsync(state);
            var (code, json, _) = await SendAsync(http, HttpMethod.Post, path, body);
            Assert.Equal(HttpStatusCode.BadRequest, code);
            Assert.Contains(reason, json.GetProperty("error").GetString());
        }
        finally
        {
            close();
        }
    }

    [Theory]
    [InlineData("/v1/lookup", """{ "fingerprint": "AQADtE", "duration": 215 }""")]
    [InlineData("/v1/search", """{ "artist": "Someone", "title": "Something" }""")]
    public async Task Lookups_answer_503_with_the_builds_progress_until_ready(string path, string body)
    {
        var http = await StartAsync();
        var (code, json, response) = await SendAsync(http, HttpMethod.Post, path, body);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, code);
        Assert.StartsWith("not ready: the data hasn't been built yet", json.GetProperty("error").GetString());
        Assert.Equal("waiting", json.GetProperty("build").GetProperty("stage").GetString());
        Assert.NotNull(response.Headers.RetryAfter);
    }

    [Theory]
    [InlineData("/v1/recording/")]
    [InlineData("/v1/release/")]
    public async Task Recordings_and_releases_take_an_MBID(string path)
    {
        var http = await StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(http, HttpMethod.Get, path + "not-an-mbid")).Code);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(http, HttpMethod.Get, path + "5b11f4ce-a62d-471e-81fc-a69a8278c7da")).Code);
    }

    [Fact]
    public async Task Errors_are_JSON_too()
    {
        var http = await StartAsync();
        var (code, json, _) = await SendAsync(http, HttpMethod.Get, "/nothing-here");
        Assert.Equal(HttpStatusCode.NotFound, code);
        Assert.False(string.IsNullOrEmpty(json.GetProperty("error").GetString()));

        var (wrong, _, response) = await SendAsync(http, HttpMethod.Get, "/v1/lookup");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrong);
        Assert.Contains("POST", response.Content.Headers.Allow);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await SendAsync(http, HttpMethod.Post, "/v1/status", "{}")).Code);
    }

    [Fact]
    public async Task With_a_key_every_request_has_to_send_it()
    {
        var http = await StartAsync(key: Key);
        var (none, json, _) = await SendAsync(http, HttpMethod.Get, "/v1/status");
        Assert.Equal(HttpStatusCode.Unauthorized, none);
        Assert.Contains("X-Api-Key", json.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(http, HttpMethod.Get, "/v1/status", key: "test-key-0123456780")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(http, HttpMethod.Post, "/v1/lookup", "{}")).Code);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(http, HttpMethod.Get, "/v1/status", key: Key)).Code);
    }

    [Fact]
    public async Task Recordings_and_releases_are_answered_once_the_MusicBrainz_data_is_built()
    {
        var store = FakeDump.Build(Path.Combine(folder.Path, "build"));
        var state = new ServerState { MusicBrainz = store };
        try
        {
            var http = await StartAsync(state);

            var (code, json, _) = await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-000000005000");
            Assert.Equal(HttpStatusCode.OK, code);
            var recording = json.GetProperty("recording");
            Assert.Equal("Song One", recording.GetProperty("title").GetString());
            Assert.Equal(215000, recording.GetProperty("length").GetInt64());
            Assert.Equal("Ada Band", recording.GetProperty("artists")[0].GetProperty("name").GetString());
            Assert.Equal("pop", recording.GetProperty("genres")[0].GetProperty("name").GetString());
            Assert.Equal("Ada Band", recording.GetProperty("artists")[0].GetProperty("sort_name").GetString());
            Assert.Equal("GBAAA9700001", recording.GetProperty("isrcs")[0].GetString());
            var release = json.GetProperty("releases")[0];
            Assert.Equal("22222222-0000-4000-8000-000000000100", release.GetProperty("mbid").GetString());
            Assert.Equal("album", release.GetProperty("group").GetProperty("type").GetString());
            Assert.False(release.GetProperty("group").TryGetProperty("secondary", out _)); // missing values are left out
            Assert.Equal(1, release.GetProperty("medium").GetProperty("position").GetInt32());
            Assert.Equal("1", release.GetProperty("track").GetProperty("number").GetString());
            Assert.Equal("77777777-0000-4000-8000-000000009001", release.GetProperty("track").GetProperty("mbid").GetString());
            Assert.Equal("Ada Band", release.GetProperty("track").GetProperty("artists")[0].GetProperty("name").GetString());
            Assert.Equal("eng", release.GetProperty("language").GetString());
            Assert.Equal("Latn", release.GetProperty("script").GetString());
            Assert.False(release.GetProperty("medium").TryGetProperty("title", out _));
            Assert.True(release.GetProperty("cover").GetProperty("front").GetBoolean());
            Assert.Equal("https://coverartarchive.org/release/22222222-0000-4000-8000-000000000100/front-500",
                release.GetProperty("cover").GetProperty("thumbnails").GetProperty("500").GetString());
            Assert.Equal("CC-BY-NC-SA-3.0", json.GetProperty("licenses").GetProperty("cover").GetString());
            Assert.False(release.TryGetProperty("media", out _));
            Assert.Equal("CC0-1.0", json.GetProperty("licenses").GetProperty("musicbrainz").GetString());
            Assert.Equal("CC-BY-NC-SA-3.0", json.GetProperty("licenses").GetProperty("genres").GetString());
            Assert.False(json.GetProperty("licenses").TryGetProperty("acoustid", out _));

            // A merged MBID finds the recording that replaced it.
            var (_, merged, _) = await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-00000000dead");
            Assert.Equal("11111111-0000-4000-8000-000000005000", merged.GetProperty("recording").GetProperty("mbid").GetString());

            var (_, plain, _) = await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-000000005000?genres=false&covers=false&releases=1");
            Assert.False(plain.GetProperty("recording").TryGetProperty("genres", out _));
            Assert.Equal(1, plain.GetProperty("releases").GetArrayLength());
            Assert.False(plain.GetProperty("licenses").TryGetProperty("genres", out _));
            Assert.False(plain.GetProperty("releases")[0].GetProperty("cover").TryGetProperty("front", out _));
            Assert.False(plain.GetProperty("licenses").TryGetProperty("cover", out _));
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-000000005000?covers=perhaps")).Code);

            var (releaseCode, whole, _) = await SendAsync(http, HttpMethod.Get, "/v1/release/22222222-0000-4000-8000-000000000100");
            Assert.Equal(HttpStatusCode.OK, releaseCode);
            var media = whole.GetProperty("release").GetProperty("media");
            Assert.Equal(2, media.GetArrayLength());
            Assert.Equal("Bonus", media[1].GetProperty("title").GetString());
            Assert.Equal("77777777-0000-4000-8000-000000009002", media[0].GetProperty("track_list")[1].GetProperty("mbid").GetString());
            Assert.Equal("Song Two\twith a tab", media[0].GetProperty("track_list")[1].GetProperty("title").GetString());
            Assert.Equal("11111111-0000-4000-8000-000000005001", media[0].GetProperty("track_list")[1].GetProperty("recording").GetProperty("mbid").GetString());

            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(http, HttpMethod.Get, "/v1/release/99999999-0000-4000-8000-000000000000")).Code);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-000000005000?releases=many")).Code);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-000000005000?genres=maybe")).Code);
            // Lookups still wait for the whole first build.
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(http, HttpMethod.Post, "/v1/lookup", "{}")).Code);
        }
        finally
        {
            store.Dispose();
        }
    }

    [Fact]
    public async Task Status_command_reads_the_running_copy()
    {
        var settings = new Settings { DataFolder = folder.Path, Listen = "127.0.0.1:0", Key = Key };
        var app = ApiServer.Build(settings, new ServerState(), LogTo.None);
        apps.Add(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        settings.Listen = new Uri(app.Urls.Single()).Authority;

        var asked = await StatusCommand.TryGetAsync(settings, TimeSpan.FromSeconds(10));
        Assert.True(asked.Answered);
        Assert.Equal(HttpStatusCode.OK, asked.Code);

        settings.Key = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await StatusCommand.TryGetAsync(settings, TimeSpan.FromSeconds(10))).Code);
    }
}
