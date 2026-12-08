using System.Text.RegularExpressions;

namespace Strongthium.MusicId.MusicBrainz;

/// <summary>A MusicBrainz export in the downloads folder, ready to build from.</summary>
/// <param name="Derived">mbdump-derived.tar.bz2, for genres; null when it isn't downloaded, and isn't on its way.</param>
/// <param name="Covers">mbdump-cover-art-archive.tar.bz2, for front covers; the same.</param>
public sealed record FetchedExport(string Name, string Core, string? Derived, string? Covers = null);

/// <summary>
/// Where the MusicBrainz builds are, in the data folder: <c>musicbrainz/&lt;export&gt;/</c>, one folder a build, and
/// <c>musicbrainz/current</c> naming the one in use. A build is made in <c>musicbrainz/next/</c> and renamed when it's
/// finished, so a stopped or failed build never touches the one in use.
/// </summary>
public static partial class MusicBrainzFolder
{
    public const string CoreFile = "mbdump.tar.bz2";
    public const string DerivedFile = "mbdump-derived.tar.bz2";
    public const string CoversFile = "mbdump-cover-art-archive.tar.bz2";
    private const string CurrentFile = "current";
    private const string NextFolder = "next";

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex ExportName();

    public static string Root(string dataFolder) => Path.Combine(dataFolder, "musicbrainz");

    /// <summary>The build in use: its folder, when it's there and finished.</summary>
    public static string? Current(string dataFolder)
    {
        var pointer = Path.Combine(Root(dataFolder), CurrentFile);
        if (!File.Exists(pointer)) return null;
        var name = File.ReadAllText(pointer).Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var folder = Path.Combine(Root(dataFolder), name);
        return File.Exists(Path.Combine(folder, Manifest.FileName)) ? folder : null;
    }

    /// <summary>The newest export in the downloads folder (laid out as music-id-fetch lays it out) whose core file has
    /// been downloaded and checked: a file under its own name has been. Its derived and cover-art files are waited for
    /// while they're still being downloaded (a .part file), and left out when they aren't being downloaded at all.</summary>
    public static FetchedExport? Newest(string downloads)
    {
        var root = Path.Combine(downloads, "musicbrainz");
        if (!Directory.Exists(root)) return null;
        foreach (var folder in Directory.EnumerateDirectories(root).Where(path => ExportName().IsMatch(Path.GetFileName(path))).OrderDescending(StringComparer.Ordinal))
        {
            var core = Path.Combine(folder, CoreFile);
            var derived = Path.Combine(folder, DerivedFile);
            var covers = Path.Combine(folder, CoversFile);
            if (!File.Exists(core) || File.Exists(derived + ".part") || File.Exists(covers + ".part")) continue;
            return new FetchedExport(Path.GetFileName(folder), core, File.Exists(derived) ? derived : null, File.Exists(covers) ? covers : null);
        }
        return null;
    }

    /// <summary>Whether <paramref name="export"/> is newer than the build in use (or there's none).</summary>
    public static bool IsNewer(FetchedExport export, Manifest? current) =>
        current is null
        || string.CompareOrdinal(export.Name, current.Export) > 0
        || (export.Name == current.Export && export.Derived is not null && !current.Genres)
        || (export.Name == current.Export && export.Covers is not null && !current.Covers);

    /// <summary>Builds an export beside the build in use, and makes it the one in use once it's finished. Returns its
    /// folder.</summary>
    public static string Build(string dataFolder, FetchedExport export, IProgress<double>? progress, CancellationToken cancel)
    {
        var root = Root(dataFolder);
        Directory.CreateDirectory(root);
        var next = Path.Combine(root, NextFolder);
        if (Directory.Exists(next)) Directory.Delete(next, recursive: true);
        try
        {
            MusicBrainzBuilder.Build(export.Name, export.Core, export.Derived, next, progress, cancel, export.Covers);
        }
        catch
        {
            TryDelete(next);
            throw;
        }

        // A folder of the export's name, or a new one beside it if that's taken (by the build in use, say).
        var name = export.Name;
        for (var n = 2; Directory.Exists(Path.Combine(root, name)); n++) name = $"{export.Name}-{n}";
        var folder = Path.Combine(root, name);
        Directory.Move(next, folder);
        var pointer = Path.Combine(root, CurrentFile);
        File.WriteAllText(pointer + ".new", name + "\n");
        File.Move(pointer + ".new", pointer, overwrite: true);
        return folder;
    }

    /// <summary>Deletes the builds other than the one in use, and a stopped one. A build still open can't be deleted on
    /// Windows: it's left for the next time.</summary>
    public static void RemoveOld(string dataFolder, string? keep)
    {
        var root = Root(dataFolder);
        if (!Directory.Exists(root)) return;
        foreach (var folder in Directory.EnumerateDirectories(root))
            if (keep is null || !Path.GetFullPath(folder).Equals(Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) TryDelete(folder);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Open, or in the way: the next start tries again.
        }
    }
}
