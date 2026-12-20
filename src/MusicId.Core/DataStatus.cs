namespace Strongthium.MusicId;

/// <summary>The MusicBrainz data being answered from.</summary>
public sealed record MusicBrainzData(string Export, long Recordings, long Releases, long? DiscIds = null);

/// <summary>The AcoustID data being answered from: the days replayed, through <see cref="Through"/>.</summary>
public sealed record AcoustIdData(DateOnly Through, long Fingerprints);

/// <summary>How the last refresh went.</summary>
public sealed record RefreshOutcome(DateTimeOffset At, bool Ok, string Message);

/// <summary>Where a build is: a short <see cref="Stage"/> a program can test, a sentence for people, and how far along it
/// is when that's known.</summary>
public sealed record BuildProgress(string Stage, string Message, double? Percent = null);

/// <summary>What the server answers from, as <c>GET /v1/status</c> reports it. Lookups are answered only once
/// <see cref="Ready"/>, which is when the first build has finished.</summary>
public sealed record DataStatus(
    bool Ready,
    MusicBrainzData? MusicBrainz,
    AcoustIdData? AcoustId,
    DateTimeOffset? Built,
    bool Refreshing,
    RefreshOutcome? LastRefresh,
    BuildProgress? Build)
{
    /// <summary>Before the first build.</summary>
    public static DataStatus NotBuilt { get; } = new(false, null, null, null, false, null,
        new BuildProgress("waiting", "The data hasn't been built yet, so there's nothing to answer from."));
}

/// <summary>What a running server knows that changes while it runs. Each value is replaced whole, so a request always
/// sees one consistent status.</summary>
public sealed class ServerState
{
    private volatile DataStatus data = DataStatus.NotBuilt;
    private volatile Version? updateAvailable;
    private volatile MusicBrainz.MusicBrainzStore? musicBrainz;
    private volatile AcoustId.AcoustIdStore? acoustId;

    public DataStatus Data { get => data; set => data = value; }

    /// <summary>A newer release than the one running, once the daily check has found one.</summary>
    public Version? UpdateAvailable { get => updateAvailable; set => updateAvailable = value; }

    /// <summary>The MusicBrainz build being answered from, once there is one. A request takes a reference to it
    /// (TryAcquire), so that a build replaced meanwhile stays open until the request has finished.</summary>
    public MusicBrainz.MusicBrainzStore? MusicBrainz { get => musicBrainz; set => musicBrainz = value; }

    /// <summary>Asks for a refresh now (<c>POST /v1/refresh</c>), once the server is keeping its data.</summary>
    public Action? RefreshNow { get; set; }

    /// <summary>The AcoustID index being searched, once there is one, taken by a request in the same way.</summary>
    public AcoustId.AcoustIdStore? AcoustId { get => acoustId; set => acoustId = value; }
}
