using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Strongthium.MusicId;

/// <summary>
/// The shapes of the API's answers. Their fields are a contract clients are built against: fields are added, never
/// renamed or taken away. Names are snake_case, and a value that's missing is left out rather than sent empty.
/// </summary>
internal static class Api
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Answers are JSON for programs, never put in a web page, so only what JSON itself needs is escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Every error: <c>{"error": "short reason"}</c>, with the build's progress when it's because there's no
    /// data yet.</summary>
    public sealed record Failure(string Error, BuildAnswer? Build = null);

    public sealed record BuildAnswer(string Stage, string Message, double? Percent);

    /// <summary><see cref="DiscIds"/>: how many disc IDs the disc lookups know; left out by a music-id without them.</summary>
    public sealed record MusicBrainzAnswer(string Export, long Recordings, long Releases, long? DiscIds = null);

    public sealed record AcoustIdAnswer(string Through, long Fingerprints);

    public sealed record RefreshAnswer(string At, bool Ok, string Message);

    public sealed record DataAnswer(MusicBrainzAnswer? Musicbrainz, AcoustIdAnswer? Acoustid, string? Built, bool Refreshing, RefreshAnswer? LastRefresh, BuildAnswer? Build);

    public sealed record SourceAnswer(string Name, string License, string Credit, string Url, string LicenseUrl);

    public sealed record UpdateAnswer(string? Available);

    /// <summary>The answer to <c>POST /v1/refresh</c>.</summary>
    public sealed record RefreshStarted(bool Refreshing, string Message);

    public sealed record Status(string Version, bool Ready, DataAnswer Data, IReadOnlyList<SourceAnswer> Sources, UpdateAnswer Update);

    public static Status StatusOf(ServerState state)
    {
        var data = state.Data;
        return new Status(
            Updater.RunningVersion.ToString(4),
            data.Ready,
            new DataAnswer(
                data.MusicBrainz is { } mb ? new MusicBrainzAnswer(mb.Export, mb.Recordings, mb.Releases, mb.DiscIds) : null,
                data.AcoustId is { } acoustId ? new AcoustIdAnswer(acoustId.Through.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), acoustId.Fingerprints) : null,
                Time(data.Built),
                data.Refreshing,
                data.LastRefresh is { } last ? new RefreshAnswer(Time(last.At)!, last.Ok, last.Message) : null,
                BuildOf(data)),
            [.. DataSources.All.Select(source => new SourceAnswer(source.Name, source.License, source.Credit, source.Url, source.LicenseUrl))],
            new UpdateAnswer(state.UpdateAvailable?.ToString(4)));
    }

    public static BuildAnswer? BuildOf(DataStatus data) =>
        data.Build is { } build ? new BuildAnswer(build.Stage, build.Message, build.Percent is { } percent ? Math.Round(percent, 1) : null) : null;

    /// <summary>A time as the API gives it: UTC, to the second, like 2026-12-06T03:12:00Z.</summary>
    public static string? Time(DateTimeOffset? time) =>
        time?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
