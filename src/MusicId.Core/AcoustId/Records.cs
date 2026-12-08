using System.Runtime.InteropServices;
using Strongthium.MusicId.Dumps;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.AcoustId;

// The replay's own tables (state/), and the index the server reads (index/). Changing a state record changes
// ReplayProgress.CurrentFormat; changing an index record changes AcoustIdManifest.CurrentFormat.

/// <summary>An AcoustID track, by its AcoustID id.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct TrackState
{
    public Gid Gid;
    public int NewId;        // the track it was merged into, or 0
    public uint Created;     // seconds since 1970
}

/// <summary>A fingerprint, by its AcoustID id: its track (from track_fingerprint) and where its values are kept (from
/// fingerprint).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct FingerprintState
{
    public int Track;
    public int SubmissionCount;
    public uint Attached;    // when track_fingerprint's row was created
    public uint Created;     // when the fingerprint was created
    public int Count;        // how many values
    public ushort Length;    // the song's length in seconds
    public ushort Reserved;
    public int Day;          // the day its fingerprint row was read, counted from AcoustID's first day as 1
    public ulong Location;   // in the archive: see Archive.Location
}

/// <summary>A link from a track to a MusicBrainz recording, as its newest row says.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct LinkState
{
    public int Track;
    public Gid Mbid;
    public int SubmissionCount;
    public uint Created;
    public uint Updated;
    public int Disabled;     // 1 when disabled
}

/// <summary>A fingerprint in the index ("doc"), numbered in track order so a track's fingerprints are together.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct DocRecord
{
    public ulong Location;
    public int FingerprintId;
    public int Track;        // index into tracks.bin
    public int Count;
    public ushort Length;
    public ushort Reserved;
}

/// <summary>An AcoustID with fingerprints or links: its gid and its links in links.bin.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct IndexTrack
{
    public Gid Gid;
    public int Id;           // AcoustID's track id
    public uint FirstLink;
    public int LinkCount;
}

/// <summary>An enabled link as an index found it, before the links of a track were combined: kept beside the index
/// (<c>update-links.bin</c>, in the order of its tracks) so that a patch can combine a track's links again without reading
/// every link.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SourceLink
{
    public int IndexTrack;   // index into tracks.bin
    public int Track;        // the AcoustID track the link names, before merges
    public Gid Mbid;
    public int SubmissionCount;
}

/// <summary>A key and the number it maps to, in files sorted by key.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct KeyValue
{
    public int Key;
    public int Value;
}

/// <summary>A recording an AcoustID links to, with how many submissions said so.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct IndexLink
{
    public Gid Mbid;
    public int SubmissionCount;
}

internal static class GidExtensions
{
    public static Gid ToGid(this Guid guid)
    {
        var (hi, lo) = Mbid.Split(guid);
        return new Gid(hi, lo);
    }
}
