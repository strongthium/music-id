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

    [Fact]
    public async Task Once_both_are_built_status_reports_AcoustID_and_lookups_answer_501_until_they_exist()
    {
        var state = new ServerState
        {
            Data = new DataStatus(true, new MusicBrainzData("20261205-002220", 2, 3), new AcoustIdData(new DateOnly(2026, 12, 5), 95_222_388),
                DateTimeOffset.UnixEpoch, false, null, null),
        };
        var http = await StartAsync(state);

        var (_, status, _) = await SendAsync(http, HttpMethod.Get, "/v1/status");
        Assert.True(status.GetProperty("ready").GetBoolean());
        var acoustId = status.GetProperty("data").GetProperty("acoustid");
        Assert.Equal("2026-12-05", acoustId.GetProperty("through").GetString());
        Assert.Equal(95_222_388, acoustId.GetProperty("fingerprints").GetInt64());

        foreach (var (path, body) in new[] { ("/v1/lookup", """{ "fingerprint": "AQADtE", "duration": 215 }"""), ("/v1/search", """{ "title": "Something" }""") })
        {
            var (code, json, response) = await SendAsync(http, HttpMethod.Post, path, body);
            Assert.Equal(HttpStatusCode.NotImplemented, code);
            Assert.NotEmpty(json.GetProperty("error").GetString()!);
            Assert.Null(response.Headers.RetryAfter);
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
            Assert.False(release.GetProperty("cover").TryGetProperty("front", out _));
            Assert.False(release.TryGetProperty("media", out _));
            Assert.Equal("CC0-1.0", json.GetProperty("licenses").GetProperty("musicbrainz").GetString());
            Assert.Equal("CC-BY-NC-SA-3.0", json.GetProperty("licenses").GetProperty("genres").GetString());
            Assert.False(json.GetProperty("licenses").TryGetProperty("acoustid", out _));

            // A merged MBID finds the recording that replaced it.
            var (_, merged, _) = await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-00000000dead");
            Assert.Equal("11111111-0000-4000-8000-000000005000", merged.GetProperty("recording").GetProperty("mbid").GetString());

            var (_, plain, _) = await SendAsync(http, HttpMethod.Get, "/v1/recording/11111111-0000-4000-8000-000000005000?genres=false&releases=1");
            Assert.False(plain.GetProperty("recording").TryGetProperty("genres", out _));
            Assert.Equal(1, plain.GetProperty("releases").GetArrayLength());
            Assert.False(plain.GetProperty("licenses").TryGetProperty("genres", out _));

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
