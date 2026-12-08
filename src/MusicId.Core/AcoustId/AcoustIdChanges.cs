using System.Globalization;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// The ids a batch of replayed days touched: the tracks of its <c>track</c> rows, the fingerprints of its
/// <c>fingerprint</c> and <c>track_fingerprint</c> rows, and the links (their place in the link table) of its
/// <c>track_mbid</c> rows. Kept beside the replay's tables, in <c>state/changes/</c>, one file per batch, so an index can be
/// brought up to date by looking only at what changed (<see cref="IndexPatch"/>).
/// </summary>
/// <remarks>An id named that didn't really change does no harm: bringing an index up to date with it gives the same
/// index. So does a batch written twice, after a replay stopped and was started again.</remarks>
internal sealed class AcoustIdChanges
{
    const int Magic = 0x4D494348;
    const int Version = 1;

    public required DateOnly First { get; init; }
    public required DateOnly Last { get; init; }
    public required int[] Tracks { get; init; }
    public required int[] Fingerprints { get; init; }
    public required int[] Links { get; init; }

    public static string Folder(string root) => Path.Combine(root, "state", "changes");

    static string FileName(DateOnly first, DateOnly last) =>
        string.Create(CultureInfo.InvariantCulture, $"{first:yyyy-MM-dd}_{last:yyyy-MM-dd}.bin");

    /// <summary>Saves a batch's changes. Done before the replay saves its progress, so no saved day lacks them.</summary>
    public static void Write(string root, DateOnly first, DateOnly last, IEnumerable<int> tracks, IEnumerable<int> fingerprints, IEnumerable<int> links)
    {
        var folder = Folder(root);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName(first, last));
        using (var file = new BinaryWriter(File.Create(path + ".new")))
        {
            file.Write(Magic);
            file.Write(Version);
            var lists = new[] { Distinct(tracks), Distinct(fingerprints), Distinct(links) };
            foreach (var list in lists) file.Write(list.Length);
            foreach (var list in lists)
                foreach (var id in list) file.Write(id);
        }
        File.Move(path + ".new", path, overwrite: true);
    }

    static int[] Distinct(IEnumerable<int> ids)
    {
        var array = ids.ToArray();
        Array.Sort(array);
        int n = 0;
        for (int i = 0; i < array.Length; i++)
            if (n == 0 || array[i] != array[n - 1]) array[n++] = array[i];
        return array[..n];
    }

    static IEnumerable<(DateOnly First, DateOnly Last, string Path)> Files(string root)
    {
        var folder = Folder(root);
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.bin"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length == 21 && name[10] == '_'
                && DateOnly.TryParseExact(name[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)
                && DateOnly.TryParseExact(name[11..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
                && first <= last)
                yield return (first, last, path);
        }
    }

    /// <summary>Everything the days after <paramref name="after"/>, through <paramref name="through"/>, touched; null when
    /// any of those days has no changes saved (it was replayed by a music-id from before they were kept). A damaged file
    /// counts as missing.</summary>
    public static AcoustIdChanges? Since(string root, DateOnly after, DateOnly through)
    {
        if (through <= after) return new AcoustIdChanges { First = through, Last = through, Tracks = [], Fingerprints = [], Links = [] };
        var files = Files(root).Where(file => file.Last > after && file.First <= through).OrderBy(file => file.First).ToList();
        var next = after.AddDays(1);
        foreach (var file in files)
        {
            if (file.First > next) break;
            if (file.Last >= next) next = file.Last.AddDays(1);
        }
        if (next <= through) return null;

        List<int> tracks = [], fingerprints = [], links = [];
        foreach (var file in files)
        {
            using var reader = new BinaryReader(File.OpenRead(file.Path));
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version) return null;
            int t = reader.ReadInt32(), f = reader.ReadInt32(), l = reader.ReadInt32();
            if (t < 0 || f < 0 || l < 0 || 4L * (5 + t + f + l) != reader.BaseStream.Length) return null;   // damaged: built in full
            for (int i = 0; i < t; i++) tracks.Add(reader.ReadInt32());
            for (int i = 0; i < f; i++) fingerprints.Add(reader.ReadInt32());
            for (int i = 0; i < l; i++) links.Add(reader.ReadInt32());
        }
        return new AcoustIdChanges
        {
            First = after.AddDays(1), Last = through,
            Tracks = Distinct(tracks), Fingerprints = Distinct(fingerprints), Links = Distinct(links),
        };
    }

    /// <summary>Deletes the changes of days through <paramref name="through"/>, once an index holds them all.</summary>
    public static void Prune(string root, DateOnly through)
    {
        foreach (var file in Files(root).Where(file => file.Last <= through).ToList())
            try { File.Delete(file.Path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
