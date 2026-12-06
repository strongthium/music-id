namespace Strongthium.MusicId;

/// <summary>Where some of the data comes from, under which license, and the credit its license asks for.</summary>
/// <param name="License">An SPDX identifier, as the API gives it.</param>
public sealed record DataSource(string Name, string License, string LicenseUrl, string Credit, string Url);

/// <summary>
/// The sources of the data music-id downloads and answers with. A data license goes with the data, not with the program
/// that serves it: music-id's MIT license covers its code only. <c>GET /v1/status</c> lists these, and <c>about</c> shows
/// them. The first three are the API's contract and keep their names and order; finer ones are added after them.
/// </summary>
public static class DataSources
{
    public const string Cc0 = "https://creativecommons.org/publicdomain/zero/1.0/";
    public const string CcByNcSa3Us = "https://creativecommons.org/licenses/by-nc-sa/3.0/us/";
    public const string CcBySa3 = "https://creativecommons.org/licenses/by-sa/3.0/";

    public static IReadOnlyList<DataSource> All { get; } =
    [
        new("MusicBrainz", "CC0-1.0", Cc0,
            "Music data from MusicBrainz (https://musicbrainz.org), made available by the MetaBrainz Foundation under CC0 1.0.",
            "https://musicbrainz.org"),
        new("MusicBrainz tags and genres", "CC-BY-NC-SA-3.0", CcByNcSa3Us,
            "Tags and genres from MusicBrainz (https://musicbrainz.org), by the MetaBrainz Foundation, licensed under CC BY-NC-SA 3.0 US.",
            "https://musicbrainz.org/doc/About/Data_License"),
        new("AcoustID", "CC-BY-SA-3.0", CcBySa3,
            "Fingerprints and AcoustIDs from AcoustID (https://acoustid.org), by its contributors, licensed under CC BY-SA 3.0.",
            "https://acoustid.org"),
        new("AcoustID MusicBrainz mapping", "CC0-1.0", Cc0,
            "Links from AcoustIDs to MusicBrainz recordings from AcoustID (https://acoustid.org), by its contributors, under CC0 1.0.",
            "https://acoustid.org/license"),
    ];

    /// <summary>The sources and their licenses, as <c>about</c> lists them.</summary>
    public const string Listing = """
          MusicBrainz (https://musicbrainz.org), from the MetaBrainz Foundation:
            core data (mbdump)                      CC0 1.0              https://creativecommons.org/publicdomain/zero/1.0/
            tags and genres (mbdump-derived), the
            Cover Art Archive index, other files    CC BY-NC-SA 3.0 US   https://creativecommons.org/licenses/by-nc-sa/3.0/us/
          AcoustID (https://acoustid.org), by AcoustID's contributors:
            fingerprints, AcoustIDs and the rest    CC BY-SA 3.0         https://creativecommons.org/licenses/by-sa/3.0/
            the MusicBrainz mapping (track_mbid)    CC0 1.0              https://creativecommons.org/publicdomain/zero/1.0/
        """;
}
