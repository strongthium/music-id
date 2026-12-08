using System.Globalization;
using System.Text.Json;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Where the AcoustID data lives in the data folder: <c>acoustid/state</c> and <c>acoustid/archive</c> (the replay,
/// kept and added to), and <c>acoustid/index/</c>: indexes, each built beside the one in use and then switched to (as
/// the MusicBrainz builds are), and inside the one in use, the patch of the days since it was built
/// (<see cref="IndexPatch"/>), made again after each refresh and switched to the same way. Once a patch has grown to
/// about 0.25% of its index (a fortnight of AcoustID's days), it's rolled into a new index (<see cref="RollIn"/>), which
/// keeps the term lists of the old one and the patch where they are: an old index's folder is kept for them, emptied of
/// everything else.
/// </summary>
public static class AcoustIdFolder
{
    const string CurrentFile = "current";
    const string NextFolder = "next";
    const string PatchFile = "patch";
    const string PatchNextFolder = "patch-next";

    /// <summary>A patch is rolled into a new index once it adds, drops or moves this many docs, or 0.25% of the index's,
    /// whichever is more.</summary>
    public const long RollInAfterChanges = 10_000;

    public static string Root(string dataFolder) => Path.Combine(dataFolder, "acoustid");

    public static string ArchiveFolder(string dataFolder) => Path.Combine(Root(dataFolder), "archive");

    static string IndexRoot(string dataFolder) => Path.Combine(Root(dataFolder), "index");

    /// <summary>The index in use, or null.</summary>
    static string? CurrentIndex(string dataFolder) => Pointed(IndexRoot(dataFolder), CurrentFile);

    /// <summary>The folder a pointer file in <paramref name="folder"/> names, when it's there.</summary>
    static string? Pointed(string folder, string file)
    {
        var pointer = Path.Combine(folder, file);
        if (!File.Exists(pointer)) return null;
        var name = File.ReadAllText(pointer).Trim();
        var target = Path.Combine(folder, name);
        return name.Length > 0 && !name.Contains("..") && name.IndexOfAny(['/', '\\']) < 0 && Directory.Exists(target) ? target : null;
    }

    static void Point(string folder, string file, string name)
    {
        var pointer = Path.Combine(folder, file);
        File.WriteAllText(pointer + ".new", name + "\n");
        File.Move(pointer + ".new", pointer, overwrite: true);
    }

    /// <summary>What's in use, to open with <see cref="AcoustIdStore"/>: the patch of the index in use when it has one,
    /// or the index itself; or null.</summary>
    public static string? Current(string dataFolder)
    {
        var index = CurrentIndex(dataFolder);
        if (index is null) return null;
        var patch = Pointed(index, PatchFile);
        return patch is not null && File.Exists(Path.Combine(patch, AcoustIdPatchManifest.FileName)) ? patch : index;
    }

    /// <summary>Stops using the patch of the index in use, when it can't be opened: the next refresh makes it again.</summary>
    public static void DropPatch(string dataFolder)
    {
        if (CurrentIndex(dataFolder) is { } index)
            try { File.Delete(Path.Combine(index, PatchFile)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    static AcoustIdManifest? ReadManifest(string? index)
    {
        var path = index is null ? null : Path.Combine(index, AcoustIdManifest.FileName);
        if (path is null || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(path), AcoustIdReplay.Json.Options); }
        catch (JsonException) { return null; }
    }

    static AcoustIdPatchManifest? ReadPatch(string? folder)
    {
        var path = folder is null ? null : Path.Combine(folder, AcoustIdPatchManifest.FileName);
        if (path is null || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<AcoustIdPatchManifest>(File.ReadAllText(path), AcoustIdReplay.Json.Options); }
        catch (JsonException) { return null; }
    }

    /// <summary>The index in use, with its patch's day and counts when it has one.</summary>
    public static AcoustIdManifest? CurrentManifest(string dataFolder)
    {
        var index = CurrentIndex(dataFolder);
        var manifest = ReadManifest(index);
        if (manifest is null) return null;
        var patch = ReadPatch(Current(dataFolder));
        return patch is null || !AcoustIdPatchManifest.Readable(patch.Format) ? manifest : patch.Apply(manifest);
    }

    static bool Usable(AcoustIdManifest? manifest, FingerprintCodec codec) =>
        manifest is not null && AcoustIdManifest.Readable(manifest.Format) && manifest.Codec == codec.Id;

    /// <summary>Whether downloaded days wait to be replayed, or what's in use is behind the replay or of an older
    /// format.</summary>
    public static bool HasWork(string dataFolder, string downloads)
    {
        var progress = AcoustIdReplay.ReadProgress(Root(dataFolder));
        if (DailyFiles.Find(downloads, progress?.Through).Count > 0) return true;
        var manifest = CurrentManifest(dataFolder);
        return progress?.Through is DateOnly through
            && (manifest is null || manifest.Through != through || !Usable(manifest, FingerprintCodec.Default));
    }

    /// <summary>
    /// Replays the downloaded days not yet replayed, then brings what's in use up to date: with a new patch of the index
    /// in use when it can be patched, or else with a new index, built in full. Returns the folder to open, or null
    /// when nothing has been replayed.
    /// </summary>
    public static string? Build(string dataFolder, string downloads, Action<double, string>? progress, CancellationToken cancel, DateOnly? until = null) =>
        Build(dataFolder, replay => DailyFiles.Find(downloads, replay.Through, until).Count > 0,
            (replay, steps) => replay.Run(downloads, steps, cancel, until), downloads, progress, cancel);

    /// <summary>The same, replaying these days (music-id's own form, published: <see cref="CondensedDay"/>), which have
    /// to follow the last day replayed.</summary>
    public static string? Build(string dataFolder, IReadOnlyList<IAcoustIdDay> days, Action<double, string>? progress, CancellationToken cancel) =>
        Build(dataFolder, _ => days.Count > 0, (replay, steps) => replay.Run(days, steps, cancel), null, progress, cancel);

    /// <summary><paramref name="tagFiles"/>: AcoustID's own files, to read the tags of days replayed before tags were
    /// kept; null when there are none.</summary>
    static string? Build(string dataFolder, Func<AcoustIdReplay, bool> hasDays, Func<AcoustIdReplay, IProgress<ReplayStep>, int> replayDays,
        string? tagFiles, Action<double, string>? progress, CancellationToken cancel)
    {
        var root = Root(dataFolder);
        using var replay = new AcoustIdReplay(root);
        var index = CurrentIndex(dataFolder);
        var indexManifest = ReadManifest(index);
        bool usable = Usable(indexManifest, replay.Codec);

        // An index built before patches were possible gets the tables they need, while the replay is still where it was.
        if (usable && !IndexTables.Has(index!) && Pointed(index!, PatchFile) is null && indexManifest!.Through == replay.Through && hasDays(replay))
        {
            progress?.Invoke(0, "Preparing the fingerprint index for daily patches…");
            IndexBuilder.AddUpdateTables(replay, index!, null);
        }

        replayDays(replay, new Progress(step => progress?.Invoke(step.Fraction * 0.8, step.Message)));
        if (replay.Through is not DateOnly through) return null;

        // The tags of days replayed before tags were kept, then all of them into the index in use, whose patch is made
        // again below.
        bool retagged = false;
        if (!replay.TagsComplete && tagFiles is not null)
            replay.CatchUpTags(tagFiles, new Progress(step => progress?.Invoke(0.8, step.Message)), cancel);
        if (usable && replay.TagsComplete && !indexManifest!.TagsComplete && IndexTables.Has(index!))
        {
            progress?.Invoke(0.8, "Giving the fingerprint index its submitted tags…");
            retagged = IndexTables.AddTags(replay, index!);
            if (retagged) indexManifest = ReadManifest(index);
        }

        if (retagged && indexManifest!.Through == through)
        {
            DropPatch(dataFolder);
            return index;
        }
        var manifest = CurrentManifest(dataFolder);
        if (!retagged && manifest is not null && manifest.Through == through && Usable(manifest, replay.Codec)) return Current(dataFolder);

        if (usable && IndexTables.Has(index!) && AcoustIdChanges.Since(root, indexManifest!.Through, through) is { } changes)
        {
            var next = Path.Combine(index!, PatchNextFolder);
            TryDelete(next);
            try
            {
                if (IndexPatch.Build(index!, replay, changes, next, (fraction, message) => progress?.Invoke(0.8 + 0.2 * fraction, message), cancel) is not null)
                {
                    var name = Unique(index!, "patch-" + Day(through));
                    Directory.Move(next, Path.Combine(index!, name));
                    Point(index!, PatchFile, name);
                    return Path.Combine(index!, name);
                }
            }
            finally
            {
                TryDelete(next);
            }
        }

        return BuildIndex(dataFolder, replay, through, null, (fraction, message) => progress?.Invoke(0.8 + 0.2 * fraction, message), cancel);
    }

    /// <summary>Whether the patch in use has grown enough to be rolled into a new index.</summary>
    public static bool ShouldRollIn(string dataFolder)
    {
        var patch = ReadPatch(Current(dataFolder));
        var index = ReadManifest(CurrentIndex(dataFolder));
        // A patch of an older format is made again by the next refresh, and rolled in then: rolling it in now would
        // mean building the index in full.
        return patch is not null && index is not null && patch.Format == AcoustIdPatchManifest.CurrentFormat
            && patch.Changes >= Math.Max(index.Docs / 400, RollInAfterChanges);
    }

    /// <summary>
    /// Rolls the patch in use into a new index (<see cref="IndexRoll"/>), and makes it the one in use: or builds one in
    /// full, when the patch can't be rolled in. Returns its folder, or null when there's no patch, or the replay has
    /// moved on since it was made.
    /// </summary>
    public static string? RollIn(string dataFolder, Action<double, string>? progress, CancellationToken cancel)
    {
        var current = Current(dataFolder);
        var patch = ReadPatch(current);
        if (current is null || patch is null) return null;
        using var replay = new AcoustIdReplay(Root(dataFolder));
        if (replay.Through != patch.Through) return null;
        return BuildIndex(dataFolder, replay, patch.Through, current, progress, cancel);
    }

    static string BuildIndex(string dataFolder, AcoustIdReplay replay, DateOnly through, string? patch, Action<double, string>? progress, CancellationToken cancel)
    {
        var indexes = IndexRoot(dataFolder);
        Directory.CreateDirectory(indexes);
        var next = Path.Combine(indexes, NextFolder);
        TryDelete(next);
        var name = Unique(indexes, Day(through));
        try
        {
            AcoustIdManifest? built = null;
            if (patch is not null)
                built = IndexRoll.Build(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(patch))!, patch, replay, next, name, progress, cancel);
            if (built is null)
            {
                TryDelete(next);
                IndexBuilder.Build(replay, next, progress, cancel);
            }
        }
        catch
        {
            TryDelete(next);
            throw;
        }

        Directory.Move(next, Path.Combine(indexes, name));
        Point(indexes, CurrentFile, name);
        AcoustIdChanges.Prune(Root(dataFolder), through);
        return Path.Combine(indexes, name);
    }

    static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    static string Unique(string folder, string name)
    {
        var unique = name;
        for (var n = 2; Directory.Exists(Path.Combine(folder, unique)); n++) unique = $"{name}-{n}";
        return unique;
    }

    /// <summary>
    /// Deletes the indexes and patches other than <paramref name="keep"/> (what's open: a patch, or an index) and its
    /// index, but for the term lists that index keeps in their folders: of those, only the lists are kept. One still open
    /// is left for the next time; so is one being built.
    /// </summary>
    public static void RemoveOld(string dataFolder, string? keep)
    {
        var indexes = IndexRoot(dataFolder);
        if (!Directory.Exists(indexes)) return;
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var kept = keep is null ? null : Full(keep);
        var keptIndex = kept is not null && File.Exists(Path.Combine(kept, AcoustIdPatchManifest.FileName)) ? Path.GetDirectoryName(kept) : kept;
        var lists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keptIndex is not null && ReadManifest(keptIndex) is { } manifest)
            foreach (var segment in manifest.SegmentsOf(Path.GetFileName(keptIndex)))
                try { lists.Add(Full(AcoustIdStore.SegmentFolder(keptIndex, segment))); }
                catch (InvalidDataException) { return; }   // a manifest naming what it can't: delete nothing

        // Deletes a folder but for the term lists it keeps, and those of the folders in it, and whatever's in use.
        void Clear(string folder, bool inUse)
        {
            var full = Full(folder);
            bool keepAll = inUse || full.Equals(kept, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(folder) is NextFolder or PatchNextFolder;
            bool keepLists = lists.Contains(full);
            if (!keepAll && !keepLists && !lists.Any(l => l.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                TryDelete(folder);
                return;
            }
            if (!keepAll)
                foreach (var file in Directory.EnumerateFiles(folder))
                    if (!keepLists || Path.GetFileName(file) is not ("terms.bin" or "counts.bin" or "directory.bin"))
                        try { File.Delete(file); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            foreach (var inner in Directory.EnumerateDirectories(folder)) Clear(inner, false);
        }
        foreach (var folder in Directory.EnumerateDirectories(indexes))
            if (Path.GetFileName(folder) != NextFolder)
                Clear(folder, keptIndex is not null && Full(folder).Equals(keptIndex, StringComparison.OrdinalIgnoreCase));
    }

    static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    sealed class Progress(Action<ReplayStep> report) : IProgress<ReplayStep>
    {
        public void Report(ReplayStep value) => report(value);
    }
}
