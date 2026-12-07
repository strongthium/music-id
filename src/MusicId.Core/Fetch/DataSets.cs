using System.Text.Json.Serialization;

namespace Strongthium.MusicId.Fetch;

/// <summary>Where a file comes from.</summary>
public enum Source { MusicBrainz, AcoustId }

/// <summary>Where the two data sets are published, and from when. Tests point these at a made-up server.</summary>
public sealed record Endpoints(Uri MusicBrainz, Uri AcoustId, DateOnly AcoustIdFirstDay)
{
    /// <summary>MusicBrainz's full exports, and AcoustID's daily files, which start on 2011-08-19.</summary>
    public static Endpoints Public { get; } = new(
        new Uri("https://data.metabrainz.org/pub/musicbrainz/data/fullexport/"),
        new Uri("https://data.acoustid.org/"),
        new DateOnly(2011, 8, 19));
}

/// <summary>One part of a data set that can be chosen, with a line saying what it is.</summary>
public sealed record Part(string Name, string Description, bool UsedByMusicId);

/// <summary>The parts of each data set, and which of them music-id uses.</summary>
public static class DataSets
{
    /// <summary>MusicBrainz's export files, without <c>.tar.bz2</c>.</summary>
    public static IReadOnlyList<Part> MusicBrainzParts { get; } =
    [
        new("mbdump", "The core data: artists, releases, recordings, labels and the rest. CC0.", true),
        new("mbdump-derived", "Tags (and so genres), ratings and annotations. CC BY-NC-SA 3.0 US.", true),
        new("mbdump-cover-art-archive", "Which releases have which cover images. CC BY-NC-SA 3.0 US.", true),
        new("mbdump-cdstubs", "CD stubs: untrusted, anonymously submitted discs. CC0.", false),
        new("mbdump-editor", "The editors, without personal details. CC BY-NC-SA 3.0 US.", false),
        new("mbdump-edit", "The whole edit history: about 16 GB. CC BY-NC-SA 3.0 US.", false),
        new("mbdump-stats", "Statistics about the data. CC BY-NC-SA 3.0 US.", false),
        new("mbdump-event-art-archive", "Which events have which images. CC BY-NC-SA 3.0 US.", false),
        new("mbdump-documentation", "Relationship examples and guidelines. CC BY-NC-SA 3.0 US.", false),
        new("mbdump-wikidocs", "Which wiki pages are shown on the site. CC BY-NC-SA 3.0 US.", false),
    ];

    /// <summary>AcoustID's daily tables.</summary>
    public static IReadOnlyList<Part> AcoustIdParts { get; } =
    [
        new("fingerprint", "The fingerprints themselves: about 408 GB of the whole. CC BY-SA 3.0.", true),
        new("track", "The AcoustIDs. CC BY-SA 3.0.", true),
        new("track_fingerprint", "Which AcoustID each fingerprint belongs to. CC BY-SA 3.0.", true),
        new("track_mbid", "Links from AcoustIDs to MusicBrainz recordings: AcoustID's MusicBrainz mapping, CC0.", true),
        new("meta", "Tags submitted with fingerprints (title, artist, album), for AcoustIDs with no MusicBrainz recording: about 5.8 GB. CC BY-SA 3.0.", true),
        new("track_meta", "Which AcoustID each submitted tag belongs to: about 4.4 GB. CC BY-SA 3.0.", true),
        new("track_puid", "Old MusicDNS PUIDs. CC BY-SA 3.0.", false),
    ];

    public static IReadOnlyList<string> DefaultMusicBrainz { get; } = [.. MusicBrainzParts.Where(part => part.UsedByMusicId).Select(part => part.Name)];
    public static IReadOnlyList<string> DefaultAcoustId { get; } = [.. AcoustIdParts.Where(part => part.UsedByMusicId).Select(part => part.Name)];
}

/// <summary>What to download, and where to.</summary>
public sealed class FetchOptions
{
    public string DataFolder { get; set; } = DefaultDataFolder;
    public List<string> MusicBrainz { get; set; } = [.. DataSets.DefaultMusicBrainz];
    public List<string> AcoustId { get; set; } = [.. DataSets.DefaultAcoustId];
    /// <summary>Downloads at once from each of the two servers.</summary>
    public int Connections { get; set; } = 2;
    /// <summary>Check the files downloaded before again, rather than trusting that they were checked then.</summary>
    [JsonIgnore] public bool Recheck { get; set; }

    public const int MaxConnections = 4;

    /// <summary>On Windows, <c>D:\music-id-data</c> when there's a D: drive, or else a folder in the user's own; on
    /// Linux, <c>~/music-id-data</c>.</summary>
    public static string DefaultDataFolder =>
        OperatingSystem.IsWindows() && Directory.Exists(@"D:\")
            ? @"D:\music-id-data"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "music-id-data");

    /// <summary>What's wrong with these options, in a sentence, or null.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(DataFolder)) return "Choose a folder to download into.";
        if (!Path.IsPathFullyQualified(DataFolder)) return $"The data folder has to be a full path: {DataFolder}";
        if (MusicBrainz.Count == 0 && AcoustId.Count == 0) return "Choose at least one MusicBrainz file or AcoustID table.";
        foreach (var name in MusicBrainz)
            if (!DataSets.MusicBrainzParts.Any(part => part.Name == name)) return $"There's no MusicBrainz file called {name}.";
        foreach (var name in AcoustId)
            if (!DataSets.AcoustIdParts.Any(part => part.Name == name)) return $"There's no AcoustID table called {name}.";
        if (Connections is < 1 or > MaxConnections) return $"Downloads at once has to be from 1 to {MaxConnections}.";
        return null;
    }
}
