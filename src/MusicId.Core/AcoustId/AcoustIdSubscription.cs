using System.Security.Cryptography;
using System.Text.Json;
using Strongthium.MusicId.Fetch;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// Keeps the AcoustID data up to date from a published set (<see cref="AcoustIdPublisher"/>) instead of AcoustID's daily
/// files: the first time, its base, put in place as it is, then each day after the last one replayed, replayed as
/// AcoustID's own days are. <c>source</c> is the address of the folder that holds <c>acoustid/</c>, or that folder on
/// this computer. Files are downloaded into <c>acoustid-incoming/</c> in the data folder, checked against their SHA-256,
/// and taken away once used; a stopped download continues where it was.
/// </summary>
public sealed class AcoustIdSubscription(string dataFolder, string source, HttpClient http)
{
    readonly string incoming = Path.Combine(dataFolder, "acoustid-incoming");

    public string Source => source;

    bool Remote => source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    Uri FileUri(string relative) => new(new Uri(source.EndsWith('/') ? source : source + "/"), "acoustid/" + relative);

    /// <summary>The published set's manifest.</summary>
    public async Task<PublishManifest> ManifestAsync(CancellationToken cancel)
    {
        var text = Remote
            ? await http.GetStringAsync(FileUri(PublishManifest.FileName), cancel)
            : await File.ReadAllTextAsync(Path.Combine(source, "acoustid", PublishManifest.FileName), cancel);
        var manifest = JsonSerializer.Deserialize<PublishManifest>(text, AcoustIdReplay.Json.Options)
            ?? throw new InvalidDataException("The published AcoustID data's manifest is empty.");
        if (manifest.Format != PublishManifest.CurrentFormat || manifest.Codec != FingerprintCodec.Default.Id)
            throw new InvalidDataException("The published AcoustID data is of another format: a newer music-id reads it.");
        return manifest;
    }

    /// <summary>Whether the set has a base to start from, or days after the last one replayed.</summary>
    public async Task<bool> HasWorkAsync(CancellationToken cancel)
    {
        var through = AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(dataFolder))?.Through;
        var manifest = await ManifestAsync(cancel);
        return through is null ? manifest.Base is not null : manifest.Days.Any(day => day.Day > through) || AcoustIdFolder.CurrentManifest(dataFolder)?.Through != through;
    }

    /// <summary>Brings the AcoustID data up to date: the folder to switch to, or null when nothing changed.</summary>
    public async Task<string?> UpdateAsync(Action<double, string>? progress, CancellationToken cancel)
    {
        var manifest = await ManifestAsync(cancel);
        var root = AcoustIdFolder.Root(dataFolder);
        if (AcoustIdReplay.ReadProgress(root) is null)
        {
            if (manifest.Base is not { } @base) return null;
            await InstallBaseAsync(@base, progress, cancel);
        }
        var through = AcoustIdReplay.ReadProgress(root)!.Through!.Value;
        var wanted = manifest.Days.Where(day => day.Day > through).OrderBy(day => day.Day).ToList();
        if (wanted.Count > 0 && wanted[0].Day != through.AddDays(1))
            throw new InvalidDataException($"The published AcoustID data starts again after {through:yyyy-MM-dd}: delete the acoustid folder to start from its base.");

        progress?.Invoke(0, $"Downloading {wanted.Count:N0} days of AcoustID's data…");
        var files = await GetAsync(wanted.Select(day => (day.File.Path, day.File)).ToList(), "days", cancel);
        var days = files.Select(path => (IAcoustIdDay)new CondensedDay(path, FingerprintCodec.Default)).ToList();
        var folder = AcoustIdFolder.Build(dataFolder, days, (fraction, message) => progress?.Invoke(0.1 + 0.9 * fraction, message), cancel);
        foreach (var path in files) File.Delete(path);
        return folder;
    }

    /// <summary>Puts the base in place: its tables, archives and index, the replay's progress last, so a base half put in
    /// place is started again.</summary>
    async Task InstallBaseAsync(PublishedBase @base, Action<double, string>? progress, CancellationToken cancel)
    {
        progress?.Invoke(0, $"Downloading the AcoustID data through {@base.Through:yyyy-MM-dd}: {@base.Files.Sum(f => f.Bytes) / 1e9:0.#} GB…");
        var root = AcoustIdFolder.Root(dataFolder);
        var stored = @base.Files.Select(file => (AcoustIdPublisher.StoredPath(@base, file), file)).ToList();
        var files = await GetAsync(stored, "base", cancel);

        foreach (var sub in new[] { "state", "archive", "tags", "index" })
            if (Directory.Exists(Path.Combine(root, sub))) Directory.Delete(Path.Combine(root, sub), recursive: true);
        string? progressFile = null;
        for (int i = 0; i < files.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var file = @base.Files[i];
            var target = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            progress?.Invoke(0.05, $"Putting the AcoustID data in place: {file.Path}");
            if (file.Path == "state/progress.json")
            {
                progressFile = files[i];
                continue;
            }
            if (file.Packed == "br")
            {
                AcoustIdPublisher.Unpack(files[i], target);
                if (new FileInfo(target).Length != file.Unpacked) throw new InvalidDataException($"{file.Path} unpacked to another size.");
                File.Delete(files[i]);
            }
            else File.Move(files[i], target, overwrite: true);
        }
        File.WriteAllText(Path.Combine(root, "index", "current"), @base.Index + "\n");
        if (progressFile is null) throw new InvalidDataException("The published base has no state/progress.json.");
        File.Move(progressFile, Path.Combine(root, "state", "progress.json"), overwrite: true);
        TryDelete(Path.Combine(incoming, "base"));
    }

    /// <summary>Gets files of the set into <c>acoustid-incoming/<paramref name="part"/>/</c>, checked against their
    /// SHA-256: downloaded from the address, or copied from the folder. Returns where each is, in order.</summary>
    async Task<List<string>> GetAsync(List<(string Stored, PublishedFile File)> files, string part, CancellationToken cancel)
    {
        var folder = Path.Combine(incoming, part);
        var local = files.Select(f => Path.Combine(folder, f.Stored.Replace('/', Path.DirectorySeparatorChar))).ToList();
        if (files.Count == 0) return local;
        if (Remote)
        {
            var catalog = new Catalog(null, null, [.. files.Select(f => new RemoteFile(Fetch.Source.AcoustId, Path.GetFileName(f.Stored), FileUri(f.Stored),
                f.Stored, f.File.Bytes, f.File.Sha256, "published-" + part, null))]);
            var fetcher = new Fetcher(http, new FetchOptions { DataFolder = folder, MusicBrainz = [], AcoustId = [], Connections = 2 }, catalog);
            var result = await fetcher.RunAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            if (result.Problem is { } problem) throw new IOException(problem);
            if (result.Failed.Count > 0) throw new IOException($"{result.Failed.Count} files of the published AcoustID data couldn't be downloaded, such as {result.Failed[0].File.Name}: {result.Failed[0].Reason}");
        }
        else
            for (int i = 0; i < files.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(local[i])!);
                var from = Path.Combine(source, "acoustid", files[i].Stored.Replace('/', Path.DirectorySeparatorChar));
                if (!(File.Exists(local[i]) && new FileInfo(local[i]).Length == files[i].File.Bytes && Sha256(local[i]) == files[i].File.Sha256))
                {
                    File.Copy(from, local[i], overwrite: true);
                    if (Sha256(local[i]) != files[i].File.Sha256) throw new InvalidDataException($"{files[i].Stored} doesn't match its SHA-256.");
                }
            }
        return local;
    }

    static string Sha256(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
