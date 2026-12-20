using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Strongthium.MusicId.MusicBrainz;

/// <summary>A file of records, memory-mapped and read in place.</summary>
internal sealed unsafe class MappedArray<T> : IDisposable where T : unmanaged
{
    private readonly MemoryMappedFile? map;
    private readonly MemoryMappedViewAccessor? view;
    private readonly byte* pointer;

    public MappedArray(string path)
    {
        var length = new FileInfo(path).Length;
        if (length % sizeof(T) != 0) throw new InvalidDataException($"{Path.GetFileName(path)} isn't a whole number of records.");
        Length = length / sizeof(T);
        Bytes = length;
        if (length == 0) return;
        // Shared for deleting, so that a build being replaced can be removed while it's still open.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        byte* acquired = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref acquired);
        pointer = acquired + view.PointerOffset;
    }

    public long Length { get; }

    public long Bytes { get; }

    public ref readonly T this[long index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((ulong)index >= (ulong)Length) throw new IndexOutOfRangeException();
            return ref ((T*)pointer)[index];
        }
    }

    /// <summary>Records from <paramref name="start"/>, as a span: fewer than 2^31 of them.</summary>
    public ReadOnlySpan<T> Slice(long start, int count)
    {
        if (start < 0 || count < 0 || start + count > Length) throw new IndexOutOfRangeException();
        return new ReadOnlySpan<T>((T*)pointer + start, count);
    }

    public void Dispose()
    {
        if (view is not null)
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
        }
        map?.Dispose();
    }
}

/// <summary>
/// One MusicBrainz build, open for answering: its files memory-mapped, read in place, never changed. Lookups find an
/// MBID by binary search, and a recording's releases through its tracks.
/// </summary>
public sealed class MusicBrainzStore : IDisposable
{
    private readonly MappedArray<byte> strings;
    private readonly MappedArray<RecordingRecord> recordings;
    private readonly MappedArray<Gid> recordingGids;
    private readonly MappedArray<MbidEntry> recordingIndex;
    private readonly MappedArray<uint> recordingTracks;
    private readonly MappedArray<GenreLink> recordingGenres;
    private readonly MappedArray<uint> recordingIsrcs;
    private readonly MappedArray<TrackRecord> tracks;
    private readonly MappedArray<Gid> trackGids;
    private readonly MappedArray<MediumRecord> mediums;
    private readonly MappedArray<ReleaseRecord> releases;
    private readonly MappedArray<Gid> releaseGids;
    private readonly MappedArray<MbidEntry> releaseIndex;
    private readonly MappedArray<GroupRecord> groups;
    private readonly MappedArray<Gid> groupGids;
    private readonly MappedArray<GenreLink> groupGenres;
    private readonly MappedArray<CreditRecord> credits;
    private readonly MappedArray<CreditNameRecord> creditNames;
    private readonly MappedArray<Gid> artistGids;
    private readonly MappedArray<uint> artistSorts;
    private readonly MappedArray<SearchEntry> searchTitles;
    private readonly MappedArray<SearchEntry> searchTitleArtists;
    private readonly MappedArray<SearchEntry> searchAlbums;
    private readonly MappedArray<SearchEntry> searchAlbumArtists;
    private readonly MappedArray<DiscEntry> discs;
    private readonly MappedArray<TocEntry> tocIndex;
    private readonly List<IDisposable> files = [];

    public MusicBrainzStore(string folder)
    {
        Folder = folder;
        var manifestPath = Path.Combine(folder, Manifest.FileName);
        if (!File.Exists(manifestPath)) throw new InvalidDataException($"{folder} isn't a finished MusicBrainz build: it has no {Manifest.FileName}.");
        Manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath)) ?? throw new InvalidDataException($"{manifestPath} is empty.");
        if (Manifest.FormatVersion != Manifest.CurrentFormat)
            throw new InvalidDataException($"{folder} was built by another version of music-id, in format {Manifest.FormatVersion}; this one reads format {Manifest.CurrentFormat}.");
        try
        {
            strings = Open<byte>("strings.bin");
            recordings = Open<RecordingRecord>("recordings.bin");
            recordingGids = Open<Gid>("recording-gids.bin");
            recordingIndex = Open<MbidEntry>("recording-index.bin");
            recordingTracks = Open<uint>("recording-tracks.bin");
            recordingGenres = Open<GenreLink>("recording-genres.bin");
            recordingIsrcs = Open<uint>("recording-isrcs.bin");
            tracks = Open<TrackRecord>("tracks.bin");
            trackGids = Open<Gid>("track-gids.bin");
            mediums = Open<MediumRecord>("mediums.bin");
            releases = Open<ReleaseRecord>("releases.bin");
            releaseGids = Open<Gid>("release-gids.bin");
            releaseIndex = Open<MbidEntry>("release-index.bin");
            groups = Open<GroupRecord>("groups.bin");
            groupGids = Open<Gid>("group-gids.bin");
            groupGenres = Open<GenreLink>("group-genres.bin");
            credits = Open<CreditRecord>("credits.bin");
            creditNames = Open<CreditNameRecord>("credit-names.bin");
            artistGids = Open<Gid>("artist-gids.bin");
            artistSorts = Open<uint>("artist-sorts.bin");
            searchTitles = Open<SearchEntry>(SearchFiles.Titles);
            searchTitleArtists = Open<SearchEntry>(SearchFiles.TitleArtists);
            searchAlbums = Open<SearchEntry>(SearchFiles.Albums);
            searchAlbumArtists = Open<SearchEntry>(SearchFiles.AlbumArtists);
            discs = Open<DiscEntry>("discs.bin");
            tocIndex = Open<TocEntry>("toc-index.bin");
        }
        catch
        {
            Dispose();
            throw;
        }
        if (recordings.Length != recordingGids.Length || releases.Length != releaseGids.Length || groups.Length != groupGids.Length
            || tracks.Length != trackGids.Length || artistGids.Length != artistSorts.Length)
        {
            Dispose();
            throw new InvalidDataException($"{folder} is damaged: its files don't agree.");
        }
    }

    private MappedArray<T> Open<T>(string name) where T : unmanaged
    {
        var array = new MappedArray<T>(Path.Combine(Folder, name));
        files.Add(array);
        Bytes += array.Bytes;
        return array;
    }

    public string Folder { get; }

    public Manifest Manifest { get; }

    /// <summary>The size of the build's files.</summary>
    public long Bytes { get; private set; }

    public long RecordingCount => recordings.Length;

    public long ReleaseCount => releases.Length;

    // The server's own reference, and one for each request reading the build. The files close when the last goes.
    private int users = 1;

    /// <summary>Takes a reference for a request; false when the build has been closed.</summary>
    public bool TryAcquire()
    {
        while (true)
        {
            var now = Volatile.Read(ref users);
            if (now == 0) return false;
            if (Interlocked.CompareExchange(ref users, now + 1, now) == now) return true;
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref users) == 0) Close();
    }

    /// <summary>Gives up the server's reference, once another build has replaced this one: it closes once the requests
    /// reading it have finished.</summary>
    public void Retire() => Release();

    /// <summary>Whether the files have been closed.</summary>
    public bool Closed => Volatile.Read(ref users) == 0;

    public void Dispose()
    {
        Volatile.Write(ref users, 0);
        Close();
    }

    private void Close()
    {
        lock (files)
        {
            foreach (var file in files) file.Dispose();
            files.Clear();
        }
    }

    // ---- Finding ----

    public int FindRecording(Guid mbid) => Find(recordingIndex, mbid);

    public int FindRelease(Guid mbid) => Find(releaseIndex, mbid);

    private static int Find(MappedArray<MbidEntry> index, Guid mbid)
    {
        var (hi, lo) = Dumps.Mbid.Split(mbid);
        long low = 0, high = index.Length - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            ref readonly var entry = ref index[mid];
            var compare = entry.Hi != hi ? entry.Hi.CompareTo(hi) : entry.Lo.CompareTo(lo);
            if (compare == 0) return (int)entry.Index;
            if (compare < 0) low = mid + 1;
            else high = mid - 1;
        }
        return -1;
    }

    // ---- Discs ----

    /// <summary>The mediums MusicBrainz ties a disc ID to, in medium order.</summary>
    public ReadOnlySpan<DiscEntry> MediumsWithDisc(DiscKey key)
    {
        static int Compare(in DiscEntry entry, DiscKey key) =>
            entry.Hi != key.Hi ? entry.Hi.CompareTo(key.Hi) : entry.Mid != key.Mid ? entry.Mid.CompareTo(key.Mid) : entry.Lo.CompareTo(key.Lo);
        long low = 0, high = discs.Length;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (Compare(discs[mid], key) < 0) low = mid + 1;
            else high = mid;
        }
        var start = low;
        high = discs.Length;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (Compare(discs[mid], key) <= 0) low = mid + 1;
            else high = mid;
        }
        return low == start ? [] : discs.Slice(start, (int)Math.Min(low - start, int.MaxValue));
    }

    /// <summary>The CD mediums with this many audio tracks whose total length, in milliseconds, is from
    /// <paramref name="least"/> to <paramref name="most"/>.</summary>
    public ReadOnlySpan<TocEntry> MediumsOfLength(uint tracks, uint least, uint most)
    {
        long Bound(uint length, bool after)
        {
            long low = 0, high = tocIndex.Length;
            while (low < high)
            {
                var mid = low + ((high - low) >> 1);
                ref readonly var entry = ref tocIndex[mid];
                var before = entry.Tracks != tracks ? entry.Tracks < tracks : after ? entry.Length <= length : entry.Length < length;
                if (before) low = mid + 1;
                else high = mid;
            }
            return low;
        }
        var start = Bound(least, after: false);
        var end = Bound(most, after: true);
        return end <= start ? [] : tocIndex.Slice(start, (int)Math.Min(end - start, int.MaxValue));
    }

    // ---- Text search ----

    /// <summary>Recordings whose title has this base key (its hash), the most released first.</summary>
    public ReadOnlySpan<SearchEntry> RecordingsTitled(ulong title) => Entries(searchTitles, title);

    /// <summary>Recordings by title and artist key together (<see cref="TextKey.Hash(ulong, ulong)"/>).</summary>
    public ReadOnlySpan<SearchEntry> RecordingsTitledBy(ulong title, ulong artist) => Entries(searchTitleArtists, TextKey.Hash(title, artist));

    /// <summary>Releases whose title has this base key.</summary>
    public ReadOnlySpan<SearchEntry> ReleasesTitled(ulong title) => Entries(searchAlbums, title);

    /// <summary>Releases by title and artist key together.</summary>
    public ReadOnlySpan<SearchEntry> ReleasesTitledBy(ulong title, ulong artist) => Entries(searchAlbumArtists, TextKey.Hash(title, artist));

    private static ReadOnlySpan<SearchEntry> Entries(MappedArray<SearchEntry> file, ulong key)
    {
        long low = 0, high = file.Length;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (file[mid].Key < key) low = mid + 1;
            else high = mid;
        }
        var start = low;
        high = file.Length;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (file[mid].Key <= key) low = mid + 1;
            else high = mid;
        }
        return low == start ? [] : file.Slice(start, (int)Math.Min(low - start, int.MaxValue));
    }

    // ---- Reading records ----

    public string Text(uint offset)
    {
        if (offset == 0) return "";
        var at = (int)0;
        var head = strings.Slice(offset, (int)Math.Min(5, strings.Length - offset));
        var length = StringPool.ReadVarint(head, ref at);
        return Encoding.UTF8.GetString(strings.Slice(offset + at, length));
    }

    public string? TextOrNull(uint offset) => offset == 0 ? null : Text(offset);

    public ref readonly RecordingRecord Recording(int index) => ref recordings[index];

    public Guid RecordingMbid(int index) => recordingGids[index].ToGuid();

    public ref readonly ReleaseRecord Release(int index) => ref releases[index];

    public Guid ReleaseMbid(int index) => releaseGids[index].ToGuid();

    public ref readonly GroupRecord Group(int index) => ref groups[index];

    public Guid GroupMbid(int index) => groupGids[index].ToGuid();

    public ref readonly MediumRecord Medium(long index) => ref mediums[index];

    public ref readonly TrackRecord Track(long index) => ref tracks[index];

    public Guid TrackMbid(long index) => trackGids[index].ToGuid();

    /// <summary>The tracks listed on a medium: they run to the next medium's first.</summary>
    public (long First, int Count) MediumTracks(long medium)
    {
        var first = mediums[medium].TrackFirst;
        var end = medium + 1 < mediums.Length ? mediums[medium + 1].TrackFirst : (uint)tracks.Length;
        return (first, (int)(end - first));
    }

    /// <summary>The tracks a recording is on.</summary>
    public ReadOnlySpan<uint> TracksOf(int recording)
    {
        ref readonly var record = ref recordings[recording];
        return recordingTracks.Slice(record.TrackFirst, (int)record.TrackCount);
    }

    /// <summary>A recording's ISRCs.</summary>
    public IEnumerable<string> Isrcs(int recording)
    {
        var record = recordings[recording];
        for (var i = record.IsrcFirst; i < record.IsrcFirst + record.IsrcCount; i++) yield return Text(recordingIsrcs[i]);
    }

    public ReadOnlySpan<GenreLink> RecordingGenres(int recording)
    {
        ref readonly var record = ref recordings[recording];
        return recordingGenres.Slice(record.GenreFirst, record.GenreCount);
    }

    public ReadOnlySpan<GenreLink> GroupGenres(int group)
    {
        ref readonly var record = ref groups[group];
        return groupGenres.Slice(record.GenreFirst, record.GenreCount);
    }

    /// <summary>An artist credit's names, in order: the artist's MBID and sort name (none when the artist isn't there),
    /// the name as credited, and what joins it to the next.</summary>
    public IEnumerable<(Guid? Artist, string? SortName, string Name, string Join)> Credit(uint credit)
    {
        if (credit == uint.MaxValue || credit >= credits.Length) yield break;
        var record = credits[credit];
        for (var i = record.NameFirst; i < record.NameFirst + record.NameCount; i++)
        {
            var name = creditNames[i];
            yield return name.Artist == uint.MaxValue
                ? (null, null, Text(name.Name), Text(name.Join))
                : (artistGids[name.Artist].ToGuid(), TextOrNull(artistSorts[name.Artist]), Text(name.Name), Text(name.Join));
        }
    }

    /// <summary>A date as the API writes it: 1997, 1997-05 or 1997-05-21; null for none.</summary>
    public static string? DateText(uint date)
    {
        if (date == 0) return null;
        var year = date / 10000;
        var month = date / 100 % 100;
        var day = date % 100;
        return month == 0 ? $"{year:0000}" : day == 0 ? $"{year:0000}-{month:00}" : $"{year:0000}-{month:00}-{day:00}";
    }

    public string? StatusName(byte status) => Name(Manifest.Statuses, status);

    public string? PrimaryTypeName(byte type) => Name(Manifest.PrimaryTypes, type);

    public string? FormatName(ushort format) => Name(Manifest.Formats, format);

    public string? CountryCode(ushort country) => Name(Manifest.Countries, country);

    public string? GenreName(ushort genre) => Name(Manifest.GenreNames, genre);

    public string? LanguageCode(ushort language) => Name(Manifest.Languages, language);

    public string? ScriptCode(ushort script) => Name(Manifest.Scripts, script);

    public IEnumerable<string> SecondaryTypeNames(uint bits)
    {
        for (var bit = 0; bit < 32; bit++)
            if ((bits & (1u << bit)) != 0 && Name(Manifest.SecondaryTypes, bit + 1) is { } name) yield return name;
    }

    private static string? Name(List<string> names, int index) => index > 0 && index < names.Count ? names[index] : null;
}
