using System.Runtime.InteropServices;

namespace Strongthium.MusicId.MusicBrainz;

// The fixed-size records of music-id's MusicBrainz files. Each file is an array of one of these, written as it is in
// memory (little-endian) and read back memory-mapped. Strings are offsets into strings.bin (0 is none). References to
// other records are their index in that file. Changing any of these changes Manifest.FormatVersion.

/// <summary>An MBID as two numbers, in the order of its text.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct Gid
{
    public ulong Hi;
    public ulong Lo;

    public Gid(ulong hi, ulong lo)
    {
        Hi = hi;
        Lo = lo;
    }

    public readonly Guid ToGuid() => Dumps.Mbid.Join(Hi, Lo);
}

/// <summary>An MBID and the record it names, in a table sorted by MBID. Merged MBIDs name the record that replaced them.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MbidEntry : IComparable<MbidEntry>
{
    public ulong Hi;
    public ulong Lo;
    public uint Index;

    public readonly int CompareTo(MbidEntry other) => Hi != other.Hi ? Hi.CompareTo(other.Hi) : Lo.CompareTo(other.Lo);
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct RecordingRecord
{
    public uint Name;
    public uint Credit;
    public uint Length;        // milliseconds; 0 when it isn't known
    public uint TrackFirst;    // into recording-tracks.bin, which lists track indexes
    public uint TrackCount;
    public uint GenreFirst;    // into recording-genres.bin
    public ushort GenreCount;
    public ushort IsrcCount;
    public uint IsrcFirst;     // into recording-isrcs.bin, which lists strings
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TrackRecord
{
    public uint Medium;
    public uint Recording;
    public uint Position;
    public uint Number;        // string
    public uint Name;          // string
    public uint Length;        // milliseconds; 0 when it isn't known
    public uint Credit;        // the track's own artist credit, which can differ from its recording's
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MediumRecord
{
    public uint Release;
    public uint TrackFirst;    // tracks are sorted by medium, then position: its tracks run to the next medium's first
    public uint TrackCount;    // how many tracks MusicBrainz says it has
    public ushort Position;
    public ushort Format;      // into the manifest's formats; 0 when it isn't known
    public uint Name;          // string: the disc's own title, such as "Bonus"
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ReleaseRecord
{
    public uint Name;
    public uint Credit;
    public uint Group;
    public uint Date;          // yyyymmdd, with 0 for a month or day that isn't known; 0 for no date
    public uint Barcode;       // string
    public uint Label;         // string
    public uint Catalog;       // string
    public uint MediumFirst;   // mediums are sorted by release, then position
    public ushort MediumCount;
    public ushort Country;     // into the manifest's countries; 0 for none
    public byte Status;        // into the manifest's statuses; 0 for none
    public byte Flags;         // FrontCover, GroupFrontCover
    public ushort Language;    // into the manifest's languages; 0 for none
    public ushort Script;      // into the manifest's scripts; 0 for none
    public ushort Reserved;

    /// <summary>In <see cref="Flags"/>: the release has a front cover at the Cover Art Archive.</summary>
    public const byte FrontCover = 1;

    /// <summary>In <see cref="Flags"/>: a release of its release group has one, which the Archive gives for the group.</summary>
    public const byte GroupFrontCover = 2;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GroupRecord
{
    public uint FirstDate;     // as ReleaseRecord.Date: the earliest of its releases'
    public uint Secondary;     // a bit for each of the manifest's secondary types
    public uint GenreFirst;    // into group-genres.bin
    public ushort GenreCount;
    public byte Primary;       // into the manifest's primary types; 0 for none
    public byte Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct CreditRecord
{
    public uint NameFirst;     // into credit-names.bin
    public uint NameCount;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct CreditNameRecord
{
    public uint Artist;        // into artist-gids.bin; uint.MaxValue when the artist isn't there
    public uint Name;          // string: the name as credited
    public uint Join;          // string: what joins it to the next name
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GenreLink
{
    public ushort Genre;       // into the manifest's genres
    public ushort Count;       // votes, at most 65,535
}

/// <summary>A disc ID and a medium MusicBrainz ties it to, in discs.bin, sorted by disc ID: one disc ID can be on the
/// mediums of several releases (pressings, countries).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct DiscEntry : IComparable<DiscEntry>
{
    public ulong Hi;
    public ulong Mid;
    public uint Lo;
    public uint Medium;

    public readonly int CompareTo(DiscEntry other) =>
        Hi != other.Hi ? Hi.CompareTo(other.Hi) : Mid != other.Mid ? Mid.CompareTo(other.Mid) : Lo != other.Lo ? Lo.CompareTo(other.Lo) : Medium.CompareTo(other.Medium);
}

/// <summary>A CD medium whose audio tracks' lengths are all known, in toc-index.bin, sorted by how many audio tracks it
/// has and then their total length: what finds a disc by its table of contents when its disc ID isn't in MusicBrainz.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TocEntry : IComparable<TocEntry>
{
    public uint Tracks;        // audio tracks: data tracks aren't counted, as a disc ID doesn't count them
    public uint Length;        // milliseconds, of the audio tracks together
    public uint Medium;

    public readonly int CompareTo(TocEntry other) =>
        Tracks != other.Tracks ? Tracks.CompareTo(other.Tracks) : Length != other.Length ? Length.CompareTo(other.Length) : Medium.CompareTo(other.Medium);
}

/// <summary>What a MusicBrainz build holds, written last, so a folder without one isn't a finished build.</summary>
public sealed class Manifest
{
    // 2: tagging fields (ISRCs, sort names, language, script, disc titles, track MBIDs and artists). 3: the search files.
    // 4: front covers, from the Cover Art Archive's index (ReleaseRecord.Flags). 5: disc IDs (discs.bin) and the
    // track-length index (toc-index.bin).
    public const int CurrentFormat = 5;
    public const string FileName = "manifest.json";

    public int FormatVersion { get; set; } = CurrentFormat;
    public string Export { get; set; } = "";
    public int Schema { get; set; }
    public string Timestamp { get; set; } = "";
    public DateTimeOffset Built { get; set; }
    public double BuildSeconds { get; set; }
    public long Recordings { get; set; }
    public long Releases { get; set; }
    public long Tracks { get; set; }
    public long Artists { get; set; }
    public bool Genres { get; set; }
    /// <summary>Whether the Cover Art Archive's index was read, so that each release says whether it has a front cover.</summary>
    public bool Covers { get; set; }
    public long FrontCovers { get; set; }
    /// <summary>The disc IDs' links to mediums (discs.bin), and the CD mediums that can be found by track lengths
    /// (toc-index.bin).</summary>
    public long DiscIds { get; set; }
    public long TocMediums { get; set; }
    public List<string> Statuses { get; set; } = [];
    public List<string> PrimaryTypes { get; set; } = [];
    public List<string> SecondaryTypes { get; set; } = [];
    public List<string> Formats { get; set; } = [];
    public List<string> Countries { get; set; } = [];
    public List<string> GenreNames { get; set; } = [];
    /// <summary>ISO 639-3 codes, such as eng.</summary>
    public List<string> Languages { get; set; } = [];
    /// <summary>ISO 15924 codes, such as Latn.</summary>
    public List<string> Scripts { get; set; } = [];
}
