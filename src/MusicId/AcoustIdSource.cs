using Strongthium.MusicId.AcoustId;
using Strongthium.MusicId.Fetch;

namespace Strongthium.MusicId;

/// <summary>
/// Where the AcoustID data comes from and how it's brought up to date: already in music-id's own condensed form, from
/// where that's published, with AcoustID's own days it doesn't have yet (<see cref="PublishedAcoustId"/>), or by
/// replaying the AcoustID days in the downloads folder (<see cref="ReplayedDownloads"/>).
/// </summary>
internal interface IAcoustIdSource
{
    /// <summary>Where it reads from, for the log and the status.</summary>
    string Where { get; }

    /// <summary>Whether there's anything newer than what's built.</summary>
    bool HasWork();

    /// <summary>Brings the data up to date, beside what's in use: the index folder to switch to, or null when nothing
    /// changed. A failure leaves what's in use as it was.</summary>
    string? Update(Action<double, string> progress, CancellationToken stop);
}

/// <summary>Replays the AcoustID days downloaded into the downloads folder (music-id-fetch's layout).</summary>
internal sealed class ReplayedDownloads(Settings settings) : IAcoustIdSource
{
    public string Where => $"the AcoustID days in {settings.DownloadsFolder}";

    public bool HasWork() => AcoustIdFolder.HasWork(settings.DataFolder, settings.DownloadsFolder);

    public string? Update(Action<double, string> progress, CancellationToken stop) =>
        AcoustIdFolder.Build(settings.DataFolder, settings.DownloadsFolder, progress, stop);
}

/// <summary>Takes the AcoustID data in music-id's own form, published with <c>music-id publish</c>, from
/// <see cref="Settings.AcoustIdFrom"/>: its base the first time, then each day after.</summary>
internal sealed class PublishedAcoustId(Settings settings, Func<HttpClient> client, Endpoints endpoints, TimeProvider clock) : IAcoustIdSource
{
    public string Where => $"the AcoustID data published at {settings.AcoustIdFrom}, and AcoustID's own days it doesn't have yet";

    public bool HasWork()
    {
        try
        {
            using var http = client();
            return new AcoustIdSubscription(settings.DataFolder, settings.AcoustIdFrom!, http, endpoints, clock).HasWorkAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException or UnauthorizedAccessException)
        {
            // Tried again on the next refresh; the log says what went wrong when it's updated.
            return false;
        }
    }

    public string? Update(Action<double, string> progress, CancellationToken stop)
    {
        try
        {
            using var http = client();
            return new AcoustIdSubscription(settings.DataFolder, settings.AcoustIdFrom!, http, endpoints, clock).UpdateAsync(progress, stop).GetAwaiter().GetResult();
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"The published AcoustID data couldn't be downloaded: {exception.Message}", exception);
        }
    }
}
