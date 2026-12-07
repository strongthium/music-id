using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Strongthium.MusicId;

/// <summary><c>music-id status</c>: asks the copy that's running for its status, and says it in words.</summary>
internal static class StatusCommand
{
    /// <summary>What asking for the status gave: whether anything answered, its HTTP status, and the answer.</summary>
    public sealed record Asked(bool Answered, HttpStatusCode? Code, string? Body, string? Problem);

    public static async Task<Asked> TryGetAsync(Settings settings, TimeSpan timeout)
    {
        using var http = new HttpClient { Timeout = timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.Endpoint.LocalUrl() + "/v1/status");
        if (settings.Key is { } key) request.Headers.Add(ApiServer.KeyHeader, key);
        try
        {
            using var response = await http.SendAsync(request);
            return new Asked(true, response.StatusCode, await response.Content.ReadAsStringAsync(), null);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return new Asked(false, null, null, exception is TaskCanceledException ? "it took too long to answer" : exception.Message);
        }
    }

    /// <summary><c>music-id refresh</c> while a copy is running: asks it to refresh now (<c>POST /v1/refresh</c>).</summary>
    public static async Task<int> AskToRefreshAsync(Settings settings)
    {
        var url = settings.Endpoint.LocalUrl();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Post, url + "/v1/refresh");
        if (settings.Key is { } key) request.Headers.Add(ApiServer.KeyHeader, key);
        try
        {
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                Console.WriteLine($"Asked the music-id running on {url} to refresh now. music-id status shows how it goes.");
                return 0;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                Console.Error.WriteLine($"music-id on {url} needs its API key: give it with --key, or run this where {Settings.FileName} can be read (as root, or an administrator).");
                return 1;
            }
            Console.Error.WriteLine($"music-id on {url} didn't refresh: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            return 1;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"A music-id is using {settings.DataFolder}, but nothing answered on {url} ({(exception is TaskCanceledException ? "it took too long to answer" : exception.Message)}).");
            return 1;
        }
    }

    public static async Task<int> RunAsync(Settings settings)
    {
        var url = settings.Endpoint.LocalUrl();
        var asked = await TryGetAsync(settings, TimeSpan.FromSeconds(10));
        if (!asked.Answered)
        {
            Console.Error.WriteLine($"Nothing answered on {url} ({asked.Problem}). Is music-id running? Where it listens is in {settings.FilePath}, or give --listen.");
            return 1;
        }
        if (asked.Code == HttpStatusCode.Unauthorized)
        {
            Console.Error.WriteLine($"music-id on {url} needs its API key: give it with --key, or run this where {Settings.FileName} can be read (as root, or an administrator).");
            return 1;
        }
        if (asked.Code != HttpStatusCode.OK)
        {
            Console.Error.WriteLine($"{url} answered {(int)asked.Code!} rather than music-id's status: {asked.Body}");
            return 1;
        }

        try
        {
            using var json = JsonDocument.Parse(asked.Body!);
            Describe(json.RootElement, url);
            return 0;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Console.Error.WriteLine($"{url} answered, but not with music-id's status: {exception.Message}");
            return 1;
        }
    }

    private static void Describe(JsonElement status, string url)
    {
        var data = status.GetProperty("data");
        Console.WriteLine($"music-id {status.GetProperty("version").GetString()} on {url}");
        var build = data.TryGetProperty("build", out var found) ? found : (JsonElement?)null;
        if (status.GetProperty("ready").GetBoolean()) Console.WriteLine("Ready: answering lookups and searches.");
        else Console.WriteLine($"Not ready yet: {build?.GetProperty("message").GetString() ?? "the data hasn't been built yet."}");
        if (build is { } progress && progress.TryGetProperty("percent", out var percent))
            Console.WriteLine($"  {progress.GetProperty("stage").GetString()}, {percent.GetDouble().ToString("0.0", CultureInfo.InvariantCulture)}% done");

        if (data.TryGetProperty("musicbrainz", out var mb))
            Console.WriteLine($"MusicBrainz: export {mb.GetProperty("export").GetString()}, {Count(mb, "recordings")} recordings, {Count(mb, "releases")} releases");
        if (data.TryGetProperty("acoustid", out var acoustId))
            Console.WriteLine($"AcoustID: through {acoustId.GetProperty("through").GetString()}, {Count(acoustId, "fingerprints")} fingerprints");
        if (data.TryGetProperty("built", out var built)) Console.WriteLine($"Built: {Local(built.GetString())}");
        if (data.GetProperty("refreshing").GetBoolean()) Console.WriteLine("Refreshing now.");
        if (data.TryGetProperty("last_refresh", out var last))
        {
            var message = last.GetProperty("message").GetString();
            Console.WriteLine($"Last refresh: {Local(last.GetProperty("at").GetString())}, {(last.GetProperty("ok").GetBoolean() ? "worked" : "failed")}{(string.IsNullOrEmpty(message) ? "" : $": {message}")}");
        }
        if (status.GetProperty("update").TryGetProperty("available", out var available))
            Console.WriteLine($"Version {available.GetString()} is out: music-id update installs it.");

        Console.WriteLine();
        Console.WriteLine("The data's licenses, which go with it:");
        foreach (var source in status.GetProperty("sources").EnumerateArray())
            Console.WriteLine($"  {source.GetProperty("name").GetString(),-30} {source.GetProperty("license").GetString()}");
    }

    private static string Count(JsonElement element, string name) => element.GetProperty(name).GetInt64().ToString("N0", CultureInfo.InvariantCulture);

    private static string Local(string? time) => DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
        ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
        : time ?? "";
}
