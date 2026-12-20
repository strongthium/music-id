using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Strongthium.MusicId;

/// <summary>Where the server's log goes: the console, systemd's journal (through the console), the Windows event log
/// when it's a service, or nowhere (the tests).</summary>
internal enum LogTo { Console, Systemd, EventLog, None }

/// <summary>
/// The HTTP API, on Kestrel. It's put together with nothing it doesn't use: no configuration files, no routing tables,
/// no web pages. Every answer is JSON, errors included (<c>{"error": "short reason"}</c>).
/// </summary>
internal static class ApiServer
{
    /// <summary>A request is a fingerprint or a few words: 64 KB is far more than either needs.</summary>
    public const int MaxRequestBytes = 64 * 1024;

    public const string KeyHeader = "X-Api-Key";

    public static WebApplication Build(Settings settings, ServerState state, LogTo log)
    {
        var endpoint = settings.Endpoint;
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBytes;
            kestrel.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(20);
            if (endpoint.Address is null) kestrel.ListenLocalhost(endpoint.Port);
            else kestrel.Listen(endpoint.Address, endpoint.Port);
        });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(10));

        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        switch (log)
        {
            case LogTo.Console or LogTo.Systemd:
                ConsoleLog(builder.Logging, log == LogTo.Systemd);
                break;
            case LogTo.EventLog:
                if (OperatingSystem.IsWindows())
                {
                    var eventLog = new Microsoft.Extensions.Logging.EventLog.EventLogSettings { SourceName = Installer.ServiceName, LogName = "Application" };
                    builder.Logging.AddEventLog(eventLog);
                }
                break;
        }

        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("music-id");
        var keyHash = settings.Key is { } key ? SHA256.HashData(Encoding.UTF8.GetBytes(key)) : null;
        app.Run(context => HandleAsync(context, state, keyHash, logger));
        return app;
    }

    /// <summary>Short, readable lines on the console: under systemd, the journal adds the time.</summary>
    public static void ConsoleLog(ILoggingBuilder logging, bool systemd)
    {
        logging.AddConsole(options => options.FormatterName = ShortLog.FormatterName);
        logging.AddConsoleFormatter<ShortLog, ShortLogOptions>(options => options.Systemd = systemd);
        logging.AddFilter("Microsoft", LogLevel.Warning);
    }

    private static async Task HandleAsync(HttpContext context, ServerState state, byte[]? keyHash, ILogger logger)
    {
        var request = context.Request;
        try
        {
            if (keyHash is not null && !KeyMatches(request.Headers[KeyHeader].ToString(), keyHash))
            {
                await WriteAsync(context, StatusCodes.Status401Unauthorized, new Api.Failure($"an API key is needed, in the {KeyHeader} header"));
                return;
            }

            var path = request.Path.Value ?? "";
            if (path.Length > 1) path = path.TrimEnd('/');
            switch (path)
            {
                case "/v1/status":
                    if (!Allowed(context, "GET")) await NotAllowedAsync(context, "GET");
                    else await WriteAsync(context, StatusCodes.Status200OK, Api.StatusOf(state));
                    return;
                case "/v1/refresh":
                    if (!Allowed(context, "POST")) await NotAllowedAsync(context, "POST");
                    else if (state.RefreshNow is not { } refresh) await NotReadyAsync(context, state.Data);
                    else
                    {
                        refresh();
                        await WriteAsync(context, StatusCodes.Status202Accepted, new Api.RefreshStarted(true,
                            "Refreshing now: MusicBrainz is asked for its latest export, and whatever is newer is built. GET /v1/status shows how it goes."));
                    }
                    return;
                case "/v1/lookup" or "/v1/search":
                    if (!Allowed(context, "POST")) await NotAllowedAsync(context, "POST");
                    else await AnswerAsync(context, state, lookup: path == "/v1/lookup");
                    return;
                case "/v1/disc":
                    if (!Allowed(context, "POST")) await NotAllowedAsync(context, "POST");
                    else await DiscAsync(context, state, discId: null);
                    return;
            }
            if (path.StartsWith("/v1/disc/", StringComparison.Ordinal))
            {
                if (!Allowed(context, "GET")) await NotAllowedAsync(context, "GET");
                else await DiscAsync(context, state, discId: path["/v1/disc/".Length..]);
                return;
            }
            foreach (var prefix in (string[])["/v1/recording/", "/v1/release/"])
            {
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (!Allowed(context, "GET")) await NotAllowedAsync(context, "GET");
                else if (!Guid.TryParseExact(path[prefix.Length..], "D", out var mbid))
                    await WriteAsync(context, StatusCodes.Status400BadRequest, new Api.Failure("that isn't an MBID: it's a UUID like 5b11f4ce-a62d-471e-81fc-a69a8278c7da"));
                else if (Options(request, out var genres, out var covers, out var releases) is { } problem)
                    await WriteAsync(context, StatusCodes.Status400BadRequest, new Api.Failure(problem));
                else await EntityAsync(context, state, prefix == "/v1/recording/", mbid, genres, covers, releases);
                return;
            }
            await WriteAsync(context, StatusCodes.Status404NotFound, new Api.Failure("not found: the API is under /v1/"));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(exception, "{Method} {Path} failed: {Message}", request.Method, request.Path.Value, exception.Message);
            if (!context.Response.HasStarted) await WriteAsync(context, StatusCodes.Status500InternalServerError, new Api.Failure("something went wrong in music-id; its log says what"));
        }
    }

    /// <summary>
    /// A lookup, once the whole first build is ready, or a search, once the MusicBrainz data is built (as the recording
    /// and release answers are); until then it's 503 with the build's progress. The request is read after that, so a
    /// client waiting for the data learns about it first.
    /// </summary>
    private static async Task AnswerAsync(HttpContext context, ServerState state, bool lookup)
    {
        var data = state.Data;
        if (lookup ? !data.Ready : state.MusicBrainz is null)
        {
            await NotReadyAsync(context, data);
            return;
        }

        if (await ReadBodyAsync(context) is not { } body) return;

        Lookups.LookupRequest? lookupRequest = null;
        Lookups.SearchRequest? searchRequest = null;
        if ((lookup ? Lookups.ReadLookup(body, out lookupRequest) : Lookups.ReadSearch(body, out searchRequest)) is { } problem)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, new Api.Failure(problem));
            return;
        }

        var store = Acquire(() => state.MusicBrainz, store => store.TryAcquire());
        if (store is null)
        {
            await NotReadyAsync(context, state.Data);
            return;
        }
        try
        {
            if (!lookup)
            {
                await WriteAsync(context, StatusCodes.Status200OK, Lookups.Search(store, searchRequest!));
                return;
            }
            var acoustId = Acquire(() => state.AcoustId, index => index.TryAcquire());
            if (acoustId is null)
            {
                await NotReadyAsync(context, state.Data);
                return;
            }
            try
            {
                await WriteAsync(context, StatusCodes.Status200OK, Lookups.Lookup(acoustId, store, lookupRequest!));
            }
            finally
            {
                acoustId.Release();
            }
        }
        finally
        {
            store.Release();
        }
    }

    /// <summary>The request's JSON object; null once an error saying what's wrong with it has been answered.</summary>
    private static async Task<JsonElement?> ReadBodyAsync(HttpContext context)
    {
        JsonElement body;
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            body = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, new Api.Failure($"the request isn't JSON: {exception.Message}"));
            return null;
        }
        catch (BadHttpRequestException exception)
        {
            await WriteAsync(context, exception.StatusCode, new Api.Failure(exception.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? $"the request is too big: at most {MaxRequestBytes / 1024} KB"
                : $"the request couldn't be read: {exception.Message}"));
            return null;
        }
        if (body.ValueKind != JsonValueKind.Object)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, new Api.Failure("the request is a JSON object, such as {\"title\": \"...\"}"));
            return null;
        }
        return body;
    }

    /// <summary>A disc by its disc ID (<c>GET /v1/disc/{discid}</c>) or its table of contents (<c>POST /v1/disc</c>),
    /// once the MusicBrainz data is built, as the recording and release answers are.</summary>
    private static async Task DiscAsync(HttpContext context, ServerState state, string? discId)
    {
        if (state.MusicBrainz is null)
        {
            await NotReadyAsync(context, state.Data);
            return;
        }
        Discs.DiscRequest? request;
        string? problem;
        if (discId is not null) problem = Discs.ReadDiscId(discId, context.Request.Query, out request);
        else if (await ReadBodyAsync(context) is { } body) problem = Discs.ReadToc(body, out request);
        else return;
        if (problem is not null)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, new Api.Failure(problem));
            return;
        }
        var store = Acquire(() => state.MusicBrainz, store => store.TryAcquire());
        if (store is null)
        {
            await NotReadyAsync(context, state.Data);
            return;
        }
        try
        {
            await WriteAsync(context, StatusCodes.Status200OK, Discs.Find(store, request!));
        }
        finally
        {
            store.Release();
        }
    }

    /// <summary>Takes a reference to the data in use; when it was replaced just then, to the one that replaced it.</summary>
    private static T? Acquire<T>(Func<T?> current, Func<T, bool> tryAcquire) where T : class
    {
        for (var tries = 0; tries < 2; tries++)
            if (current() is { } value && tryAcquire(value)) return value;
        return null;
    }

    private static Task NotReadyAsync(HttpContext context, DataStatus data)
    {
        context.Response.Headers.RetryAfter = "300";
        var reason = data.Build?.Message is { Length: > 0 } message ? char.ToLowerInvariant(message[0]) + message[1..].TrimEnd('.') : "the data hasn't been built yet";
        return WriteAsync(context, StatusCodes.Status503ServiceUnavailable, new Api.Failure($"not ready: {reason}", Api.BuildOf(data)));
    }

    /// <summary>A recording or a release by its MBID (merged MBIDs too), once the MusicBrainz data is built: that's
    /// before the whole first build is ready.</summary>
    private static Task EntityAsync(HttpContext context, ServerState state, bool recording, Guid mbid, bool genres, bool covers, int releases)
    {
        var store = state.MusicBrainz;
        if (store is null || !store.TryAcquire())
        {
            store = state.MusicBrainz; // replaced just then
            if (store is null || !store.TryAcquire()) return NotReadyAsync(context, state.Data);
        }
        try
        {
            var index = recording ? store.FindRecording(mbid) : store.FindRelease(mbid);
            if (index < 0)
                return WriteAsync(context, StatusCodes.Status404NotFound, new Api.Failure($"MusicBrainz export {store.Manifest.Export} has no {(recording ? "recording" : "release")} {mbid}"));
            return recording
                ? WriteAsync(context, StatusCodes.Status200OK, Answers.ForRecording(store, index, genres, covers, releases))
                : WriteAsync(context, StatusCodes.Status200OK, Answers.ForRelease(store, index, genres, covers));
        }
        finally
        {
            store.Release();
        }
    }

    /// <summary>The query's options: <c>genres=false</c> leaves genres out, <c>covers=false</c> the front-cover flags,
    /// and <c>releases=n</c> changes how many releases a recording lists (10 by default).</summary>
    private static string? Options(HttpRequest request, out bool genres, out bool covers, out int releases)
    {
        genres = true;
        covers = true;
        releases = Answers.DefaultReleases;
        if (request.Query.TryGetValue("genres", out var g))
        {
            if (!bool.TryParse(g.ToString(), out genres)) return "genres is true or false";
        }
        if (request.Query.TryGetValue("covers", out var c))
        {
            if (!bool.TryParse(c.ToString(), out covers)) return "covers is true or false";
        }
        if (request.Query.TryGetValue("releases", out var r))
        {
            if (!int.TryParse(r.ToString(), out releases) || releases is < 0 or > Answers.MaxReleases) return $"releases is a number from 0 to {Answers.MaxReleases}";
        }
        return null;
    }

    private static bool Allowed(HttpContext context, string method) =>
        context.Request.Method == method || (method == "GET" && HttpMethods.IsHead(context.Request.Method));

    private static Task NotAllowedAsync(HttpContext context, string method)
    {
        context.Response.Headers.Allow = method == "GET" ? "GET, HEAD" : method;
        return WriteAsync(context, StatusCodes.Status405MethodNotAllowed, new Api.Failure($"use {method} here"));
    }

    /// <summary>Compares hashes of the keys, so the time it takes says nothing about the key.</summary>
    private static bool KeyMatches(string given, byte[] keyHash) =>
        given.Length > 0 && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), keyHash);

    private static async Task WriteAsync<T>(HttpContext context, int status, T value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsHead(context.Request.Method)) return;
        await JsonSerializer.SerializeAsync(context.Response.Body, value, Api.Json, context.RequestAborted);
    }
}

internal sealed class ShortLogOptions : ConsoleFormatterOptions
{
    /// <summary>Under systemd the journal adds the time, and reads the level from a <c>&lt;n&gt;</c> at the start.</summary>
    public bool Systemd { get; set; }
}

/// <summary>A log line a person can read: the time and what happened, and the level only when it's a warning or worse.</summary>
internal sealed class ShortLog : ConsoleFormatter
{
    public const string FormatterName = "short";
    private ShortLogOptions options;

    public ShortLog(Microsoft.Extensions.Options.IOptionsMonitor<ShortLogOptions> monitor) : base(FormatterName)
    {
        options = monitor.CurrentValue;
        monitor.OnChange((changed, _) => options = changed);
    }

    public override void Write<TState>(in LogEntry<TState> entry, IExternalScopeProvider? scopes, TextWriter writer)
    {
        var message = entry.Formatter(entry.State, entry.Exception);
        if (entry.Exception is { } exception && !message.Contains(exception.Message, StringComparison.Ordinal)) message += $": {exception.Message}";
        var level = entry.LogLevel switch
        {
            LogLevel.Warning => "warning: ",
            LogLevel.Error => "error: ",
            LogLevel.Critical => "critical: ",
            _ => "",
        };
        if (options.Systemd)
        {
            var priority = entry.LogLevel switch { LogLevel.Critical => 2, LogLevel.Error => 3, LogLevel.Warning => 4, LogLevel.Debug or LogLevel.Trace => 7, _ => 6 };
            writer.WriteLine($"<{priority}>{level}{message}");
        }
        else writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {level}{message}");
    }
}
