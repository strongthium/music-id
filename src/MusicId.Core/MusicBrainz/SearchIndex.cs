using System.Runtime.InteropServices;
using System.Text;

namespace Strongthium.MusicId.MusicBrainz;

/// <summary>An entry of a search file: the hash of a key (<see cref="TextKey"/>) and a recording or release with it.
/// Files are sorted by key, and within a key the most released recordings come first.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SearchEntry
{
    public ulong Key;
    public uint Item;
}

/// <summary>The search files of a build.</summary>
internal static class SearchFiles
{
    /// <summary>Recordings by the base key of their title.</summary>
    public const string Titles = "search-titles.bin";

    /// <summary>Recordings by title and artist together: the whole credit, and each artist credited.</summary>
    public const string TitleArtists = "search-title-artists.bin";

    /// <summary>Releases by the base key of their title.</summary>
    public const string Albums = "search-albums.bin";

    /// <summary>Releases by title and artist together.</summary>
    public const string AlbumArtists = "search-album-artists.bin";
}

/// <summary>
/// Writes a build's search files from its finished record files. Every title and credit is keyed once, on every core;
/// the entries are then sorted in buckets by their key's top bits, also on every core.
/// </summary>
internal static class SearchIndexBuilder
{
    private struct SortEntry
    {
        public ulong Key;
        public uint Item;
        public uint Rank;
    }

    private const int BucketBits = 10;

    public static void Write(string folder)
    {
        using var strings = new MappedArray<byte>(Path.Combine(folder, "strings.bin"));
        using var recordings = new MappedArray<RecordingRecord>(Path.Combine(folder, "recordings.bin"));
        using var releases = new MappedArray<ReleaseRecord>(Path.Combine(folder, "releases.bin"));
        using var credits = new MappedArray<CreditRecord>(Path.Combine(folder, "credits.bin"));
        using var creditNames = new MappedArray<CreditNameRecord>(Path.Combine(folder, "credit-names.bin"));

        string Text(uint offset)
        {
            if (offset == 0) return "";
            var at = 0;
            var head = strings.Slice(offset, (int)Math.Min(5, strings.Length - offset));
            var length = StringPool.ReadVarint(head, ref at);
            return Encoding.UTF8.GetString(strings.Slice(offset + at, length));
        }

        // The artist keys of each credit: the whole credit as written, and each name in it.
        var creditKeys = new ulong[credits.Length][];
        Parallel.For(0, Parts(credits.Length), part =>
        {
            var (from, to) = Range(part, credits.Length);
            var whole = new StringBuilder();
            for (var c = from; c < to; c++)
            {
                var credit = credits[c];
                var keys = new List<ulong>((int)credit.NameCount + 1);
                whole.Clear();
                for (var n = credit.NameFirst; n < credit.NameFirst + credit.NameCount; n++)
                {
                    var name = Text(creditNames[n].Name);
                    whole.Append(name).Append(Text(creditNames[n].Join));
                    var key = TextKey.Normalize(name);
                    if (key.Length > 0) keys.Add(TextKey.Hash(key));
                }
                var all = TextKey.Normalize(whole.ToString());
                if (all.Length > 0) keys.Add(TextKey.Hash(all));
                creditKeys[c] = [.. keys.Distinct()];
            }
        });

        ulong[] KeysOf(uint credit) => credit < creditKeys.Length ? creditKeys[credit] : [];

        WritePair(folder, SearchFiles.Titles, SearchFiles.TitleArtists, recordings.Length, index =>
        {
            ref readonly var recording = ref recordings[index];
            return (Text(recording.Name), KeysOf(recording.Credit), recording.TrackCount);
        });
        WritePair(folder, SearchFiles.Albums, SearchFiles.AlbumArtists, releases.Length, index =>
        {
            ref readonly var release = ref releases[index];
            return (Text(release.Name), KeysOf(release.Credit), 0u);
        });
    }

    /// <summary>Writes the file by title alone and the one by title and artist, for items 0 to
    /// <paramref name="count"/>.</summary>
    private static void WritePair(string folder, string byTitle, string byTitleArtist, long count, Func<long, (string Title, ulong[] Artists, uint Rank)> item)
    {
        var parts = Parts(count);
        var titles = new List<SortEntry>[parts];
        var titleArtists = new List<SortEntry>[parts];
        Parallel.For(0, parts, part =>
        {
            var (from, to) = Range(part, count);
            var mine = new List<SortEntry>((int)(to - from));
            var mineArtists = new List<SortEntry>((int)(to - from) * 2);
            for (var i = from; i < to; i++)
            {
                var (title, artists, rank) = item(i);
                var key = TextKey.Hash(TextKey.Base(title));
                mine.Add(new SortEntry { Key = key, Item = (uint)i, Rank = rank });
                foreach (var artist in artists) mineArtists.Add(new SortEntry { Key = TextKey.Hash(key, artist), Item = (uint)i, Rank = rank });
            }
            titles[part] = mine;
            titleArtists[part] = mineArtists;
        });
        Save(folder, byTitle, titles);
        Save(folder, byTitleArtist, titleArtists);
    }

    /// <summary>Sorts the entries (by key, then most released first, then item) and writes them.</summary>
    private static void Save(string folder, string name, List<SortEntry>[] parts)
    {
        // Bucket by the key's top bits, which a good hash spreads evenly, then sort the buckets side by side.
        var buckets = 1 << BucketBits;
        var counts = new long[buckets + 1];
        foreach (var part in parts)
            foreach (var entry in part) counts[(entry.Key >> (64 - BucketBits)) + 1]++;
        for (var b = 0; b < buckets; b++) counts[b + 1] += counts[b];
        var total = counts[buckets];
        var sorted = new SortEntry[total];
        var next = (long[])counts.Clone();
        foreach (var part in parts)
        {
            foreach (var entry in part) sorted[next[entry.Key >> (64 - BucketBits)]++] = entry;
            part.Clear();
            part.TrimExcess();
        }
        Parallel.For(0, buckets, b =>
            sorted.AsSpan((int)counts[b], (int)(counts[b + 1] - counts[b])).Sort(static (x, y) =>
                x.Key != y.Key ? x.Key.CompareTo(y.Key) : x.Rank != y.Rank ? y.Rank.CompareTo(x.Rank) : x.Item.CompareTo(y.Item)));

        using var file = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new SearchEntry[1 << 16];
        for (long at = 0; at < total; at += buffer.Length)
        {
            var n = (int)Math.Min(buffer.Length, total - at);
            for (var i = 0; i < n; i++) buffer[i] = new SearchEntry { Key = sorted[at + i].Key, Item = sorted[at + i].Item };
            file.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, n)));
        }
    }

    private static int Parts(long count) => (int)Math.Clamp(count / 65_536, 1, Environment.ProcessorCount * 8);

    private static (long From, long To) Range(int part, long count)
    {
        var parts = Parts(count);
        return (count * part / parts, count * (part + 1) / parts);
    }
}
