using System.Text.Json;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Where the AcoustID data lives in the data folder: <c>acoustid/state</c> and <c>acoustid/archive</c> (the replay,
/// kept and added to), and <c>acoustid/index/</c> (built beside the one in use, then switched to, as the MusicBrainz
/// builds are).
/// </summary>
public static class AcoustIdFolder
{
    const string CurrentFile = "current";
    const string NextFolder = "next";

    public static string Root(string dataFolder) => Path.Combine(dataFolder, "acoustid");

    public static string ArchiveFolder(string dataFolder) => Path.Combine(Root(dataFolder), "archive");

    static string IndexRoot(string dataFolder) => Path.Combine(Root(dataFolder), "index");

    /// <summary>The index in use, or null.</summary>
    public static string? Current(string dataFolder)
    {
        var pointer = Path.Combine(IndexRoot(dataFolder), CurrentFile);
        if (!File.Exists(pointer)) return null;
        var name = File.ReadAllText(pointer).Trim();
        var folder = Path.Combine(IndexRoot(dataFolder), name);
        return name.Length > 0 && !name.Contains("..") && Directory.Exists(folder) ? folder : null;
    }

    public static AcoustIdManifest? CurrentManifest(string dataFolder)
    {
        var folder = Current(dataFolder);
        var path = folder is null ? null : Path.Combine(folder, AcoustIdManifest.FileName);
        if (path is null || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(path), AcoustIdReplay.Json.Options); }
        catch (JsonException) { return null; }
    }

    /// <summary>Whether downloaded days wait to be replayed, or the index in use is behind the replay or of an older
    /// format.</summary>
    public static bool HasWork(string dataFolder, string downloads)
    {
        var progress = AcoustIdReplay.ReadProgress(Root(dataFolder));
        if (DailyFiles.Find(downloads, progress?.Through).Count > 0) return true;
        var manifest = CurrentManifest(dataFolder);
        return progress?.Through is DateOnly through
            && (manifest is null || manifest.Through != through || manifest.Format != AcoustIdManifest.CurrentFormat || manifest.Codec != FingerprintCodec.Default.Id);
    }

    /// <summary>Replays the downloaded days not yet replayed, then builds a new index when there's anything new and
    /// makes it the one in use. Returns its folder, or null when nothing has been replayed.</summary>
    public static string? Build(string dataFolder, string downloads, Action<double, string>? progress, CancellationToken cancel, DateOnly? until = null)
    {
        var root = Root(dataFolder);
        using var replay = new AcoustIdReplay(root);
        replay.Run(downloads, new Progress(step => progress?.Invoke(step.Fraction * 0.8, step.Message)), cancel, until);
        if (replay.Through is not DateOnly through) return null;

        var manifest = CurrentManifest(dataFolder);
        if (manifest is not null && manifest.Through == through && manifest.Format == AcoustIdManifest.CurrentFormat && manifest.Codec == replay.Codec.Id)
            return Current(dataFolder);

        var indexes = IndexRoot(dataFolder);
        Directory.CreateDirectory(indexes);
        var next = Path.Combine(indexes, NextFolder);
        if (Directory.Exists(next)) Directory.Delete(next, recursive: true);
        try
        {
            IndexBuilder.Build(replay, next, (fraction, message) => progress?.Invoke(0.8 + 0.2 * fraction, message), cancel);
        }
        catch
        {
            TryDelete(next);
            throw;
        }

        var name = through.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var baseName = name;
        for (var n = 2; Directory.Exists(Path.Combine(indexes, name)); n++) name = $"{baseName}-{n}";
        Directory.Move(next, Path.Combine(indexes, name));
        var pointer = Path.Combine(indexes, CurrentFile);
        File.WriteAllText(pointer + ".new", name + "\n");
        File.Move(pointer + ".new", pointer, overwrite: true);
        return Path.Combine(indexes, name);
    }

    /// <summary>Deletes the indexes other than the one in use. One still open is left for the next time.</summary>
    public static void RemoveOld(string dataFolder, string? keep)
    {
        var indexes = IndexRoot(dataFolder);
        if (!Directory.Exists(indexes)) return;
        foreach (var folder in Directory.EnumerateDirectories(indexes))
            if (keep is null || !Path.GetFullPath(folder).Equals(Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) TryDelete(folder);
    }

    static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    sealed class Progress(Action<ReplayStep> report) : IProgress<ReplayStep>
    {
        public void Report(ReplayStep value) => report(value);
    }
}
