using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Strongthium.MusicId.Dumps;

namespace Strongthium.MusicId.MusicBrainz;

/// <summary>
/// Builds music-id's MusicBrainz files from an export: <c>mbdump.tar.bz2</c> (CC0) and, for genres,
/// <c>mbdump-derived.tar.bz2</c>, and for which releases have a front cover, <c>mbdump-cover-art-archive.tar.bz2</c>.
/// Each is read once, as a stream, straight out of the bzip2 and the tar, keeping only the
/// columns answers need. MusicBrainz's row ids are turned into record indexes at the end, so the order of the tables
/// doesn't matter. The files go in a folder of their own, and the manifest is written last.
/// </summary>
public sealed class MusicBrainzBuilder
{
    /// <summary>The MusicBrainz schemas whose columns music-id knows. Another one is refused rather than misread.</summary>
    public static readonly int[] KnownSchemas = [31];

    private readonly StringPool pool = new();
    private readonly CancellationToken cancel;
    private string timestamp = "";
    private int schema;

    public MusicBrainzBuilder(CancellationToken cancel = default) => this.cancel = cancel;

    /// <summary>Builds from the export's files into <paramref name="folder"/>, which should be empty.</summary>
    public static Manifest Build(string export, string coreFile, string? derivedFile, string folder, IProgress<double>? progress = null,
        CancellationToken cancel = default, string? coversFile = null)
    {
        var total = new FileInfo(coreFile).Length + (derivedFile is null ? 0 : new FileInfo(derivedFile).Length)
            + (coversFile is null ? 0 : new FileInfo(coversFile).Length);
        long done = 0;
        var builder = new MusicBrainzBuilder(cancel);
        var watch = Stopwatch.StartNew();
        using (var core = Open(coreFile))
            builder.ReadCore(core, () => progress?.Report((double)core.CompressedRead / total));
        done += new FileInfo(coreFile).Length;
        if (derivedFile is not null)
        {
            using var derived = Open(derivedFile);
            builder.ReadDerived(derived, () => progress?.Report((double)(done + derived.CompressedRead) / total));
            done += new FileInfo(derivedFile).Length;
        }
        if (coversFile is not null)
        {
            using var covers = Open(coversFile);
            builder.ReadCovers(covers, () => progress?.Report((double)(done + covers.CompressedRead) / total));
        }
        return builder.Write(export, folder, watch);
    }

    private static Bzip2Stream Open(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20));

    // ---- What's kept from the tables, by MusicBrainz id until the end ----

    private readonly IdMap artists = new(), credits = new(), labels = new(), mediums = new(), recordings = new(), releases = new(), groups = new();
    private readonly Column<Gid> artistGids = new(), recordingGids = new(), releaseGids = new(), groupGids = new(), trackGids = new();
    private readonly Column<uint> artistSorts = new();
    private readonly Column<(int Recording, uint Isrc)> isrcRows = new();
    private readonly Column<RawCreditName> creditNames = new();
    private readonly Column<uint> labelNames = new();
    private readonly Column<RawMedium> mediumRows = new();
    private readonly Column<RawRecording> recordingRows = new();
    private readonly Column<RawRelease> releaseRows = new();
    private readonly Column<int> groupTypes = new();
    private readonly Column<RawRedirect> recordingRedirects = new(), releaseRedirects = new();
    private readonly Column<RawEvent> events = new();
    private readonly Column<RawLabel> releaseLabels = new();
    private readonly Column<(int Group, int Type)> secondaryJoins = new();
    private readonly Column<RawTrack> trackRows = new();
    private readonly Column<RawTag> recordingTags = new(), groupTags = new();
    private readonly Dictionary<int, string> countryCodes = [], formats = [], languages = [], scripts = [], statuses = [], primaryTypes = [], secondaryTypes = [], tags = [];
    private readonly List<string> genres = [];
    private readonly Column<(long Id, int Release)> coverRows = new();
    private readonly Column<(long Id, int Type)> coverTypes = new();
    private readonly IdMap cdtocs = new();
    private readonly Column<DiscKey> cdtocKeys = new();
    private readonly Column<(int Medium, int Cdtoc)> mediumCdtocs = new();
    private int frontType = -1;
    private bool coversRead;

    private record struct RawCreditName(int Credit, int Position, int Artist, uint Name, uint Join);
    private record struct RawMedium(int Release, int Position, int Format, int TrackCount, uint Name);
    private record struct RawRecording(uint Name, int Credit, int Length);
    private record struct RawRelease(uint Name, int Credit, int Group, int Status, uint Barcode, int Language, int Script);
    private record struct RawRedirect(Gid Gid, int NewId);
    private record struct RawEvent(int Release, int Country, uint Date);
    private record struct RawLabel(int Release, int Label, uint Catalog);
    private record struct RawTrack(int Recording, int Medium, int Position, uint Number, uint Name, int Length, int Credit, bool Data);
    private record struct RawTag(int Entity, int Tag, int Count);

    // ---- Reading ----

    /// <summary>Reads the core tables from mbdump's tar (already out of its bzip2).</summary>
    public void ReadCore(Stream tar, Action? progress = null) => ReadTables(tar, new Dictionary<string, (int Columns, Action<CopyReader> Row)>
    {
        ["mbdump/iso_3166_1"] = (2, r => countryCodes[r.Int(0)] = Ascii(r.Text(1))),
        ["mbdump/artist"] = (4, r =>
        {
            artists.Add(r.Int(0));
            artistGids.Add(Gid(r, 1));
            artistSorts.Add(pool.Add(r.Text(3)));
        }),
        ["mbdump/artist_credit"] = (1, r => credits.Add(r.Int(0))),
        // A disc ID that can't be read is kept as none, so that its row's id still has a place.
        ["mbdump/cdtoc"] = (2, r =>
        {
            cdtocs.Add(r.Int(0));
            cdtocKeys.Add(DiscId.TryParse(r.Text(1), out var key) ? key : default);
        }),
        ["mbdump/artist_credit_name"] = (5, r => creditNames.Add(new(r.Int(0), r.Int(1), r.Int(2), pool.Add(r.Text(3)), pool.Add(r.Text(4))))),
        ["mbdump/isrc"] = (3, r => isrcRows.Add((r.Int(1), pool.Add(r.Text(2))))),
        ["mbdump/genre"] = (3, r => genres.Add(Encoding.UTF8.GetString(r.Text(2)))),
        ["mbdump/label"] = (3, r =>
        {
            labels.Add(r.Int(0));
            labelNames.Add(pool.Add(r.Text(2)));
        }),
        // ISO 639-3, as taggers write it; the few languages without one keep their ISO 639-2 code.
        ["mbdump/language"] = (7, r => languages[r.Int(0)] = Ascii(r.IsNull(6) || r.Text(6).IsEmpty ? r.Text(1) : r.Text(6))),
        ["mbdump/medium"] = (8, r =>
        {
            mediums.Add(r.Int(0));
            mediumRows.Add(new(r.Int(1), r.Int(2), r.Int(3), r.Int(7), pool.Add(r.Text(4))));
        }),
        ["mbdump/medium_cdtoc"] = (3, r => mediumCdtocs.Add((r.Int(1), r.Int(2)))),
        ["mbdump/medium_format"] = (2, r => formats[r.Int(0)] = Encoding.UTF8.GetString(r.Text(1))),
        ["mbdump/recording"] = (5, r =>
        {
            recordings.Add(r.Int(0));
            recordingGids.Add(Gid(r, 1));
            recordingRows.Add(new(pool.Add(r.Text(2)), r.Int(3), r.Int(4)));
        }),
        ["mbdump/recording_gid_redirect"] = (2, r => recordingRedirects.Add(new(Gid(r, 0), r.Int(1)))),
        ["mbdump/release"] = (10, r =>
        {
            releases.Add(r.Int(0));
            releaseGids.Add(Gid(r, 1));
            releaseRows.Add(new(pool.Add(r.Text(2)), r.Int(3), r.Int(4), r.Int(5), pool.Add(r.Text(9)), r.Int(7), r.Int(8)));
        }),
        ["mbdump/release_country"] = (5, r => events.Add(new(r.Int(0), r.Int(1), Date(r, 2)))),
        ["mbdump/release_unknown_country"] = (4, r => events.Add(new(r.Int(0), 0, Date(r, 1)))),
        ["mbdump/release_gid_redirect"] = (2, r => releaseRedirects.Add(new(Gid(r, 0), r.Int(1)))),
        ["mbdump/release_group"] = (5, r =>
        {
            groups.Add(r.Int(0));
            groupGids.Add(Gid(r, 1));
            groupTypes.Add(r.Int(4));
        }),
        ["mbdump/release_group_primary_type"] = (2, r => primaryTypes[r.Int(0)] = Lower(r.Text(1))),
        ["mbdump/release_group_secondary_type"] = (2, r => secondaryTypes[r.Int(0)] = Lower(r.Text(1))),
        ["mbdump/release_group_secondary_type_join"] = (2, r => secondaryJoins.Add((r.Int(0), r.Int(1)))),
        // "[none]" is how MusicBrainz says a release has no catalog number.
        ["mbdump/release_label"] = (4, r => releaseLabels.Add(new(r.Int(1), r.Int(2), r.Text(3) is var catalog && catalog.SequenceEqual("[none]"u8) ? 0 : pool.Add(catalog)))),
        ["mbdump/release_status"] = (2, r => statuses[r.Int(0)] = Lower(r.Text(1))),
        ["mbdump/script"] = (2, r => scripts[r.Int(0)] = Ascii(r.Text(1))),
        // The last column says whether it's a data track, which a disc ID doesn't count.
        ["mbdump/track"] = (12, r =>
        {
            trackGids.Add(Gid(r, 1));
            trackRows.Add(new(r.Int(2), r.Int(3), r.Int(4), pool.Add(r.Text(5)), pool.Add(r.Text(6)), r.Int(8), r.Int(7), r.Text(11).SequenceEqual("t"u8)));
        }),
    }, progress);

    /// <summary>Reads the tags from mbdump-derived's tar: the ones that are genres become the genres of recordings and
    /// release groups.</summary>
    public void ReadDerived(Stream tar, Action? progress = null) => ReadTables(tar, new Dictionary<string, (int Columns, Action<CopyReader> Row)>
    {
        ["mbdump/tag"] = (2, r => tags[r.Int(0)] = Encoding.UTF8.GetString(r.Text(1))),
        ["mbdump/recording_tag"] = (3, r =>
        {
            var count = r.Int(2);
            if (count > 0) recordingTags.Add(new(r.Int(0), r.Int(1), count));
        }),
        ["mbdump/release_group_tag"] = (3, r =>
        {
            var count = r.Int(2);
            if (count > 0) groupTags.Add(new(r.Int(0), r.Int(1), count));
        }),
    }, progress);

    /// <summary>Reads, from mbdump-cover-art-archive's tar, which images each release has at the Cover Art Archive, and
    /// which of them are front covers. The images themselves stay there.</summary>
    public void ReadCovers(Stream tar, Action? progress = null)
    {
        ReadTables(tar, new Dictionary<string, (int Columns, Action<CopyReader> Row)>
        {
            ["mbdump/cover_art_archive.art_type"] = (2, r =>
            {
                if (r.Text(1).SequenceEqual("Front"u8)) frontType = r.Int(0);
            }),
            ["mbdump/cover_art_archive.cover_art"] = (2, r => coverRows.Add((r.Long(0), r.Int(1)))),
            ["mbdump/cover_art_archive.cover_art_type"] = (2, r => coverTypes.Add((r.Long(0), r.Int(1)))),
        }, progress);
        if (frontType < 0) throw new InvalidDataException("This MusicBrainz export's cover-art index has no Front type.");
        coversRead = true;
    }

    private void ReadTables(Stream stream, Dictionary<string, (int Columns, Action<CopyReader> Row)> tables, Action? progress)
    {
        var tar = new TarReader(stream);
        var left = new HashSet<string>(tables.Keys);
        while (left.Count > 0 && tar.GetNextEntry() is { } entry)
        {
            cancel.ThrowIfCancellationRequested();
            if (entry.DataStream is not { } data) continue;
            if (entry.Name == "SCHEMA_SEQUENCE")
            {
                var text = new StreamReader(data).ReadToEnd().Trim();
                if (!int.TryParse(text, out schema) || !KnownSchemas.Contains(schema))
                    throw new InvalidDataException($"This MusicBrainz export has schema {text}, and this version of music-id knows schema {string.Join(", ", KnownSchemas)}. A newer music-id reads it.");
                continue;
            }
            if (entry.Name == "TIMESTAMP")
            {
                timestamp = new StreamReader(data).ReadToEnd().Trim();
                continue;
            }
            if (!tables.TryGetValue(entry.Name, out var table)) continue;
            if (schema == 0) throw new InvalidDataException("This MusicBrainz export doesn't say its schema before its tables.");
            var reader = new CopyReader(data);
            while (reader.Read())
            {
                if (reader.Count < table.Columns)
                    throw new InvalidDataException($"{entry.Name} has {reader.Count} columns in row {reader.Rows:N0}, and music-id needs {table.Columns}.");
                table.Row(reader);
                if ((reader.Rows & 0xFFFF) == 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    progress?.Invoke();
                }
            }
            left.Remove(entry.Name);
            progress?.Invoke();
        }
        if (left.Count > 0) throw new InvalidDataException($"This MusicBrainz export has no {string.Join(", ", left.Order())}.");
    }

    /// <summary>Marks the releases with a front cover at the Cover Art Archive, and those whose release group has one on
    /// any of its releases (<see cref="ReleaseRecord.Flags"/>).</summary>
    private void Covers(ReleaseRecord[] records, Manifest manifest)
    {
        var fronts = new HashSet<long>();
        foreach (var (id, type) in coverTypes)
            if (type == frontType) fronts.Add(id);
        coverTypes.Release();
        long front = 0;
        foreach (var (id, release) in coverRows)
        {
            var r = releases.Find(release);
            if (r < 0 || !fronts.Contains(id) || (records[r].Flags & ReleaseRecord.FrontCover) != 0) continue;
            records[r].Flags |= ReleaseRecord.FrontCover;
            front++;
        }
        coverRows.Release();
        var groupFront = new bool[groups.Count];
        foreach (ref readonly var record in records.AsSpan())
            if ((record.Flags & ReleaseRecord.FrontCover) != 0 && record.Group != uint.MaxValue) groupFront[record.Group] = true;
        foreach (ref var record in records.AsSpan())
            if (record.Group != uint.MaxValue && groupFront[record.Group]) record.Flags |= ReleaseRecord.GroupFrontCover;
        manifest.Covers = true;
        manifest.FrontCovers = front;
    }

    private static Gid Gid(CopyReader r, int column)
    {
        var (hi, lo) = r.Uuid(column);
        return new Gid(hi, lo);
    }

    private static uint Date(CopyReader r, int column)
    {
        var year = r.Int(column);
        return year <= 0 ? 0 : (uint)(year * 10000 + Math.Clamp(r.Int(column + 1), 0, 12) * 100 + Math.Clamp(r.Int(column + 2), 0, 31));
    }

    private static string Ascii(ReadOnlySpan<byte> text) => Encoding.ASCII.GetString(text);

    private static string Lower(ReadOnlySpan<byte> text) => Encoding.UTF8.GetString(text).ToLowerInvariant();

    // ---- Putting it together ----

    /// <summary>Turns what was read into music-id's files, in <paramref name="folder"/>.</summary>
    public Manifest Write(string export, string folder, Stopwatch? watch = null)
    {
        watch ??= Stopwatch.StartNew();
        // Each file is written as soon as it's finished, and its memory let go, so that the build's steps don't add up.
        Directory.CreateDirectory(folder);
        pool.Freeze();
        Save(folder, "strings.bin", pool.WriteTo);
        pool.Release();
        Collect();
        var manifest = new Manifest { Export = export, Schema = schema, Timestamp = timestamp };

        // Names of the small tables, by index; 0 is none.
        var statusIndex = Names(statuses, manifest.Statuses);
        var primaryIndex = Names(primaryTypes, manifest.PrimaryTypes);
        var formatIndex = Names(formats, manifest.Formats);
        var secondaryIndex = Names(secondaryTypes, manifest.SecondaryTypes);
        var languageIndex = Names(Known(languages), manifest.Languages);
        var scriptIndex = Names(Known(scripts), manifest.Scripts);
        if (manifest.SecondaryTypes.Count > 33) throw new InvalidDataException("MusicBrainz has more secondary types than music-id's files hold.");
        manifest.Countries.Add("");
        var countryIndex = new Dictionary<int, ushort>();
        foreach (var (area, code) in countryCodes.OrderBy(pair => pair.Value, StringComparer.Ordinal))
        {
            var at = manifest.Countries.IndexOf(code);
            if (at < 0)
            {
                at = manifest.Countries.Count;
                manifest.Countries.Add(code);
            }
            countryIndex[area] = (ushort)at;
        }

        // Artist credits: their names in order.
        var creditRecords = new CreditRecord[credits.Count];
        var creditNameRecords = new CreditNameRecord[creditNames.Count];
        {
            var keys = new int[creditNames.Count];
            for (var i = 0; i < creditNames.Count; i++) keys[i] = credits.Find(creditNames[i].Credit);
            var order = GroupBy(keys, credits.Count, out var first, out var count);
            var at = 0;
            for (var c = 0; c < credits.Count; c++)
            {
                var slice = order.AsSpan(first[c], count[c]);
                slice.Sort((a, b) => creditNames[a].Position.CompareTo(creditNames[b].Position));
                creditRecords[c] = new CreditRecord { NameFirst = (uint)at, NameCount = (uint)slice.Length };
                foreach (var i in slice)
                {
                    var row = creditNames[i];
                    var artist = artists.Find(row.Artist);
                    creditNameRecords[at++] = new CreditNameRecord { Artist = artist < 0 ? uint.MaxValue : (uint)artist, Name = row.Name, Join = row.Join };
                }
            }
            Array.Resize(ref creditNameRecords, at);
            creditNames.Release();
        }
        Save(folder, "credits.bin", creditRecords);
        Save(folder, "credit-names.bin", creditNameRecords);
        creditRecords = [];
        creditNameRecords = [];

        // Release groups.
        var groupRecords = new GroupRecord[groups.Count];
        for (var g = 0; g < groups.Count; g++)
            groupRecords[g].Primary = (byte)(primaryIndex.TryGetValue(groupTypes[g], out var type) ? type : 0);
        foreach (var (groupId, typeId) in secondaryJoins)
        {
            var g = groups.Find(groupId);
            if (g >= 0 && secondaryIndex.TryGetValue(typeId, out var bit)) groupRecords[g].Secondary |= 1u << (bit - 1);
        }

        // Releases, their dates and countries (the earliest dated event), their labels (the first).
        var releaseRecords = new ReleaseRecord[releases.Count];
        for (var r = 0; r < releases.Count; r++)
        {
            var row = releaseRows[r];
            var group = groups.Find(row.Group);
            var credit = credits.Find(row.Credit);
            releaseRecords[r] = new ReleaseRecord
            {
                Name = row.Name,
                Credit = credit < 0 ? uint.MaxValue : (uint)credit,
                Group = group < 0 ? uint.MaxValue : (uint)group,
                Barcode = row.Barcode,
                Status = (byte)(statusIndex.TryGetValue(row.Status, out var status) ? status : 0),
                Language = (ushort)(languageIndex.TryGetValue(row.Language, out var language) ? language : 0),
                Script = (ushort)(scriptIndex.TryGetValue(row.Script, out var script) ? script : 0),
            };
        }
        releaseRows.Release();
        if (coversRead) Covers(releaseRecords, manifest);
        foreach (var e in events)
        {
            var r = releases.Find(e.Release);
            if (r < 0) continue;
            ref var record = ref releaseRecords[r];
            var country = e.Country != 0 && countryIndex.TryGetValue(e.Country, out var c) ? c : (ushort)0;
            var better = e.Date != 0 && (record.Date == 0 || e.Date < record.Date);
            if (better || (record.Date == 0 && record.Country == 0 && country != 0))
            {
                if (better) record.Date = e.Date;
                record.Country = country;
            }
        }
        events.Release();
        var labelled = new bool[releases.Count];
        foreach (var row in releaseLabels)
        {
            var r = releases.Find(row.Release);
            if (r < 0 || labelled[r]) continue;
            labelled[r] = true;
            var label = labels.Find(row.Label);
            releaseRecords[r].Label = label < 0 ? 0 : labelNames[label];
            releaseRecords[r].Catalog = row.Catalog;
        }
        releaseLabels.Release();
        labelNames.Release();
        for (var r = 0; r < releases.Count; r++)
        {
            var g = releaseRecords[r].Group;
            var date = releaseRecords[r].Date;
            if (g == uint.MaxValue || date == 0) continue;
            ref var group = ref groupRecords[g];
            if (group.FirstDate == 0 || date < group.FirstDate) group.FirstDate = date;
        }

        // Mediums, by release and then position.
        var mediumOrder = GroupBy(mediumRows, m => releases.Find(m.Release), releases.Count, out var mediumFirst, out var mediumCount);
        var newMedium = new int[mediums.Count];
        Array.Fill(newMedium, -1);
        var mediumRecords = new MediumRecord[mediumOrder.Length];
        {
            var at = 0;
            for (var r = 0; r < releases.Count; r++)
            {
                var slice = mediumOrder.AsSpan(mediumFirst[r], mediumCount[r]);
                slice.Sort((a, b) => mediumRows[a].Position.CompareTo(mediumRows[b].Position));
                releaseRecords[r].MediumFirst = (uint)at;
                releaseRecords[r].MediumCount = (ushort)Math.Min(slice.Length, ushort.MaxValue);
                foreach (var m in slice)
                {
                    var row = mediumRows[m];
                    newMedium[m] = at;
                    mediumRecords[at++] = new MediumRecord
                    {
                        Release = (uint)r,
                        Position = (ushort)Math.Clamp(row.Position, 0, ushort.MaxValue),
                        Format = (ushort)(formatIndex.TryGetValue(row.Format, out var format) ? format : 0),
                        TrackCount = (uint)Math.Max(row.TrackCount, 0),
                        Name = row.Name,
                    };
                }
            }
            Array.Resize(ref mediumRecords, at);
        }
        mediumRows.Release();

        // Disc IDs, by disc ID, each with a medium it's on.
        {
            var discEntries = new DiscEntry[mediumCdtocs.Count];
            var at = 0;
            foreach (var (mediumId, cdtocId) in mediumCdtocs)
            {
                var m = mediums.Find(mediumId);
                var c = cdtocs.Find(cdtocId);
                if (m < 0 || c < 0 || newMedium[m] < 0 || cdtocKeys[c].IsEmpty) continue;
                var key = cdtocKeys[c];
                discEntries[at++] = new DiscEntry { Hi = key.Hi, Mid = key.Mid, Lo = key.Lo, Medium = (uint)newMedium[m] };
            }
            Array.Resize(ref discEntries, at);
            Array.Sort(discEntries);
            Save(folder, "discs.bin", discEntries);
            manifest.DiscIds = at;
            mediumCdtocs.Release();
            cdtocKeys.Release();
        }

        // Tracks, by medium and then position.
        var trackOrder = GroupBy(trackRows, t => mediums.Find(t.Medium) is var m and >= 0 ? newMedium[m] : -1, mediumRecords.Length, out var trackFirst, out var trackCount);
        var trackRecords = new TrackRecord[trackOrder.Length];
        var trackRecording = new int[trackOrder.Length];
        var trackData = new bool[trackOrder.Length];
        var trackTotal = 0;
        // The tracks' MBIDs, in the same order as tracks.bin, written as they come rather than held.
        using (var trackGidFile = new GidWriter(Path.Combine(folder, "track-gids.bin")))
        {
            var at = 0;
            for (var m = 0; m < mediumRecords.Length; m++)
            {
                var slice = trackOrder.AsSpan(trackFirst[m], trackCount[m]);
                slice.Sort((a, b) => trackRows[a].Position.CompareTo(trackRows[b].Position));
                mediumRecords[m].TrackFirst = (uint)at;
                if (mediumRecords[m].TrackCount == 0) mediumRecords[m].TrackCount = (uint)slice.Length;
                var listed = 0u;
                foreach (var t in slice)
                {
                    var row = trackRows[t];
                    var recording = recordings.Find(row.Recording);
                    if (recording < 0) continue;
                    trackRecording[at] = recording;
                    trackData[at] = row.Data;
                    trackGidFile.Add(trackGids[t]);
                    trackRecords[at++] = new TrackRecord
                    {
                        Medium = (uint)m,
                        Recording = (uint)recording,
                        Position = (uint)Math.Max(row.Position, 0),
                        Number = row.Number,
                        Name = row.Name,
                        Length = (uint)Math.Max(row.Length, 0),
                        Credit = credits.Find(row.Credit) is var credit and >= 0 ? (uint)credit : uint.MaxValue,
                    };
                    listed++;
                }
                mediumRecords[m].TrackCount = Math.Max(mediumRecords[m].TrackCount, listed);
            }
            trackTotal = at;
        }
        trackRows.Release();
        trackGids.Release();
        Save(folder, "toc-index.bin", TocIndex(mediumRecords, trackRecords.AsSpan(0, trackTotal), trackData, manifest));
        trackData = [];
        // Tracks of recordings that aren't in the export are left out: the arrays are used as far as they're filled.
        Save(folder, "tracks.bin", trackRecords.AsSpan(0, trackTotal));
        Save(folder, "mediums.bin", mediumRecords);
        manifest.Tracks = trackTotal;
        trackRecords = [];
        mediumRecords = [];
        newMedium = [];

        // The releases are finished now that their mediums are.
        Save(folder, "releases.bin", releaseRecords);
        Save(folder, "release-gids.bin", releaseGids);
        Save(folder, "release-index.bin", MbidIndex(releaseGids, releaseRedirects, releases));
        releaseRecords = [];
        releaseGids.Release();
        Collect();

        // Recordings, and the tracks each is on.
        var recordingRecords = new RecordingRecord[recordings.Count];
        var recordingTracks = GroupBy(trackRecording.AsSpan(0, trackTotal), recordings.Count, out var onFirst, out var onCount);
        trackRecording = [];
        for (var r = 0; r < recordings.Count; r++)
        {
            var row = recordingRows[r];
            var credit = credits.Find(row.Credit);
            recordingRecords[r] = new RecordingRecord
            {
                Name = row.Name,
                Credit = credit < 0 ? uint.MaxValue : (uint)credit,
                Length = (uint)Math.Max(row.Length, 0),
                TrackFirst = (uint)onFirst[r],
                TrackCount = (uint)onCount[r],
            };
        }
        recordingRows.Release();
        var recordingIsrcs = Isrcs(recordingRecords);
        Collect();

        // Genres: tags whose names are genres, with their votes, most first.
        var genreIndex = new Dictionary<int, ushort>();
        manifest.GenreNames.Add("");
        foreach (var name in genres.Distinct().Order(StringComparer.Ordinal)) manifest.GenreNames.Add(name);
        var genreByName = manifest.GenreNames.Select((name, i) => (name, i)).Skip(1).ToDictionary(pair => pair.name, pair => (ushort)pair.i);
        foreach (var (id, name) in tags)
            if (genreByName.TryGetValue(name, out var genre)) genreIndex[id] = genre;
        manifest.Genres = tags.Count > 0;
        var recordingGenres = Genres(recordingTags, recordings, genreIndex, (r, first, count) =>
        {
            recordingRecords[r].GenreFirst = first;
            recordingRecords[r].GenreCount = count;
        });
        var groupGenres = Genres(groupTags, groups, genreIndex, (g, first, count) =>
        {
            groupRecords[g].GenreFirst = first;
            groupRecords[g].GenreCount = count;
        });

        Save(folder, "recordings.bin", recordingRecords);
        Save(folder, "recording-tracks.bin", MemoryMarshal.Cast<int, uint>(recordingTracks.AsSpan()));
        Save(folder, "recording-genres.bin", recordingGenres);
        Save(folder, "recording-isrcs.bin", recordingIsrcs);
        recordingIsrcs = [];
        recordingRecords = [];
        recordingTracks = [];
        Save(folder, "groups.bin", groupRecords);
        Save(folder, "group-gids.bin", groupGids);
        Save(folder, "group-genres.bin", groupGenres);
        Save(folder, "artist-gids.bin", artistGids);
        Save(folder, "artist-sorts.bin", artistSorts);
        artistSorts.Release();
        Collect();

        // The recordings' MBIDs, merged ones too, sorted for looking up.
        Save(folder, "recording-gids.bin", recordingGids);
        Save(folder, "recording-index.bin", MbidIndex(recordingGids, recordingRedirects, recordings));

        // The text search files, from the files just written.
        Collect();
        SearchIndexBuilder.Write(folder);

        manifest.Recordings = recordings.Count;
        manifest.Releases = releases.Count;
        manifest.Artists = artists.Count;
        manifest.Built = DateTimeOffset.UtcNow;
        manifest.BuildSeconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
        File.WriteAllText(Path.Combine(folder, Manifest.FileName), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return manifest;
    }

    /// <summary>The CD mediums (or those of no known format) whose every track is listed with its length, by how many
    /// audio tracks they have and how long those are together: data tracks are left out, as a disc ID leaves them out.</summary>
    private static TocEntry[] TocIndex(MediumRecord[] mediumRecords, ReadOnlySpan<TrackRecord> tracks, bool[] data, Manifest manifest)
    {
        var cd = new bool[manifest.Formats.Count];
        cd[0] = true;
        for (var f = 1; f < manifest.Formats.Count; f++)
            cd[f] = manifest.Formats[f].Contains("CD", StringComparison.OrdinalIgnoreCase) || manifest.Formats[f].Contains("DualDisc", StringComparison.OrdinalIgnoreCase);
        var entries = new List<TocEntry>();
        for (var m = 0; m < mediumRecords.Length; m++)
        {
            ref readonly var medium = ref mediumRecords[m];
            if (medium.Format >= cd.Length || !cd[medium.Format]) continue;
            var first = (int)medium.TrackFirst;
            var end = m + 1 < mediumRecords.Length ? (int)mediumRecords[m + 1].TrackFirst : tracks.Length;
            // Every track listed: a medium missing some can't be compared with a disc.
            if (end == first || end - first != medium.TrackCount) continue;
            uint audio = 0;
            long length = 0;
            var known = true;
            for (var t = first; t < end && known; t++)
            {
                if (data[t]) continue;
                known = tracks[t].Length > 0;
                audio++;
                length += tracks[t].Length;
            }
            if (!known || audio is 0 or > 99 || length > uint.MaxValue) continue;
            entries.Add(new TocEntry { Tracks = audio, Length = (uint)length, Medium = (uint)m });
        }
        var array = entries.ToArray();
        Array.Sort(array);
        manifest.TocMediums = array.Length;
        return array;
    }

    /// <summary>Gives back the memory of columns let go, between the build's steps, so that they don't add up: the large
    /// arrays are only freed by a full collection.</summary>
    private static void Collect()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    /// <summary>Names of a small table in id order, from 1; and each id's index.</summary>
    private static Dictionary<int, int> Names(Dictionary<int, string> table, List<string> names)
    {
        names.Add("");
        var index = new Dictionary<int, int>();
        foreach (var (id, name) in table.OrderBy(pair => pair.Key))
        {
            index[id] = names.Count;
            names.Add(name);
        }
        return index;
    }

    /// <summary>The rows' indexes grouped by key (a counting sort): rows with key k are order[first[k]..first[k]+count[k]],
    /// in their original order. Rows whose key is negative are left out.</summary>
    private static int[] GroupBy(ReadOnlySpan<int> keys, int keyCount, out int[] first, out int[] count)
    {
        count = new int[keyCount];
        var kept = 0;
        foreach (var key in keys)
        {
            if (key < 0) continue;
            count[key]++;
            kept++;
        }
        first = new int[keyCount];
        var sum = 0;
        for (var k = 0; k < keyCount; k++)
        {
            first[k] = sum;
            sum += count[k];
        }
        var order = new int[kept];
        var fill = (int[])first.Clone();
        for (var i = 0; i < keys.Length; i++)
            if (keys[i] >= 0) order[fill[keys[i]]++] = i;
        return order;
    }

    private static int[] GroupBy<T>(Column<T> rows, Func<T, int> key, int keyCount, out int[] first, out int[] count) where T : unmanaged
    {
        var keys = new int[rows.Count];
        for (var i = 0; i < rows.Count; i++) keys[i] = key(rows[i]);
        return GroupBy(keys, keyCount, out first, out count);
    }

    /// <summary>The entries of a small table that have a name.</summary>
    private static Dictionary<int, string> Known(Dictionary<int, string> table) =>
        table.Where(pair => pair.Value.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value);

    /// <summary>Each recording's ISRCs, in the order MusicBrainz lists them, placed in its record.</summary>
    private uint[] Isrcs(RecordingRecord[] records)
    {
        var keys = new int[isrcRows.Count];
        for (var i = 0; i < isrcRows.Count; i++) keys[i] = recordings.Find(isrcRows[i].Recording);
        var order = GroupBy(keys, recordings.Count, out var first, out var count);
        var list = new uint[order.Length];
        for (var i = 0; i < order.Length; i++) list[i] = isrcRows[order[i]].Isrc;
        for (var r = 0; r < recordings.Count; r++)
        {
            records[r].IsrcFirst = (uint)first[r];
            records[r].IsrcCount = (ushort)Math.Min(count[r], ushort.MaxValue);
        }
        isrcRows.Release();
        return list;
    }

    private static GenreLink[] Genres(Column<RawTag> rows, IdMap entities, Dictionary<int, ushort> genreIndex, Action<int, uint, ushort> place)
    {
        var keys = new int[rows.Count];
        for (var i = 0; i < rows.Count; i++) keys[i] = genreIndex.ContainsKey(rows[i].Tag) ? entities.Find(rows[i].Entity) : -1;
        var order = GroupBy(keys, entities.Count, out var first, out var count);
        var links = new GenreLink[order.Length];
        var at = 0;
        for (var e = 0; e < entities.Count; e++)
        {
            if (count[e] == 0) continue;
            var slice = order.AsSpan(first[e], count[e]);
            slice.Sort((a, b) => rows[b].Count.CompareTo(rows[a].Count));
            var start = at;
            foreach (var i in slice)
            {
                if (at - start == ushort.MaxValue) break;
                links[at++] = new GenreLink { Genre = genreIndex[rows[i].Tag], Count = (ushort)Math.Min(rows[i].Count, ushort.MaxValue) };
            }
            place(e, (uint)start, (ushort)(at - start));
        }
        rows.Release();
        Array.Resize(ref links, at);
        return links;
    }

    private static MbidEntry[] MbidIndex(Column<Gid> gids, Column<RawRedirect> redirects, IdMap ids)
    {
        var kept = 0;
        foreach (var redirect in redirects)
            if (ids.Find(redirect.NewId) >= 0) kept++;
        var array = new MbidEntry[gids.Count + kept];
        var at = 0;
        for (var i = 0; i < gids.Count; i++) array[at++] = new MbidEntry { Hi = gids[i].Hi, Lo = gids[i].Lo, Index = (uint)i };
        foreach (var redirect in redirects)
        {
            var index = ids.Find(redirect.NewId);
            if (index >= 0) array[at++] = new MbidEntry { Hi = redirect.Gid.Hi, Lo = redirect.Gid.Lo, Index = (uint)index };
        }
        redirects.Release();
        Array.Sort(array);
        return array;
    }

    private static void Save<T>(string folder, string name, ReadOnlySpan<T> items) where T : unmanaged
    {
        using var file = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        const int Slice = 1 << 20;
        for (var at = 0; at < items.Length; at += Slice)
            file.Write(MemoryMarshal.AsBytes(items.Slice(at, Math.Min(Slice, items.Length - at))));
    }

    private static void Save<T>(string folder, string name, T[] items) where T : unmanaged => Save(folder, name, (ReadOnlySpan<T>)items);

    private static void Save<T>(string folder, string name, Column<T> column) where T : unmanaged
    {
        using var file = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        foreach (var chunk in column.Chunks()) file.Write(MemoryMarshal.AsBytes(chunk.AsSpan()));
    }

    private static void Save(string folder, string name, Action<Stream> write)
    {
        using var file = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        write(file);
    }
}

/// <summary>A column of values that grows as rows are read, a million at a time: growing never copies what's there, so
/// that a column of 60 million rows takes the memory of its rows and no more.</summary>
internal sealed class Column<T> where T : unmanaged
{
    public const int Shift = 20;
    public const int ChunkLength = 1 << Shift;
    private readonly List<T[]> chunks = [];

    public int Count { get; private set; }

    public T this[int index] => chunks[index >> Shift][index & (ChunkLength - 1)];

    public void Add(T value)
    {
        var chunk = Count >> Shift;
        if (chunk == chunks.Count) chunks.Add(new T[ChunkLength]);
        chunks[chunk][Count & (ChunkLength - 1)] = value;
        Count++;
    }

    /// <summary>The values, a chunk at a time.</summary>
    public IEnumerable<ArraySegment<T>> Chunks()
    {
        for (var i = 0; i < chunks.Count; i++) yield return new ArraySegment<T>(chunks[i], 0, Math.Min(ChunkLength, Count - i * ChunkLength));
    }

    public Enumerator GetEnumerator() => new(this);

    /// <summary>Lets the memory go once the column has been used.</summary>
    public void Release()
    {
        chunks.Clear();
        Count = 0;
    }

    public struct Enumerator(Column<T> column)
    {
        private int index = -1;

        public readonly T Current => column[index];

        public bool MoveNext() => ++index < column.Count;
    }
}

/// <summary>Writes MBIDs to a file one at a time, through a small buffer.</summary>
internal sealed class GidWriter(string path) : IDisposable
{
    private readonly FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
    private readonly Gid[] buffer = new Gid[1 << 16];
    private int count;

    public void Add(Gid gid)
    {
        buffer[count++] = gid;
        if (count == buffer.Length) Flush();
    }

    private void Flush()
    {
        file.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, count)));
        count = 0;
    }

    public void Dispose()
    {
        Flush();
        file.Dispose();
    }
}

/// <summary>MusicBrainz row ids to indexes, in the order the rows were read.</summary>
internal sealed class IdMap
{
    private int[] indexes = new int[1024]; // id -> index + 1

    public int Count { get; private set; }

    public void Add(int id)
    {
        if (id < 0) throw new InvalidDataException($"A row has the id {id}.");
        if (id >= indexes.Length) Array.Resize(ref indexes, Math.Max(indexes.Length * 2, id + 1));
        if (indexes[id] != 0) throw new InvalidDataException($"Two rows have the id {id}.");
        indexes[id] = ++Count;
    }

    /// <summary>The row's index, or -1 when there's no row with that id.</summary>
    public int Find(int id) => (uint)id < (uint)indexes.Length ? indexes[id] - 1 : -1;
}
