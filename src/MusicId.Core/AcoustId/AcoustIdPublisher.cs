using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Strongthium.MusicId.AcoustId;

/// <summary>A file of a published set: where it is below <c>acoustid/</c>, its size and SHA-256 as stored, and, when
/// it's stored compressed with Brotli (<see cref="Packed"/> is <c>br</c>), its size once unpacked.</summary>
public sealed record PublishedFile(string Path, long Bytes, string Sha256, string? Packed = null, long? Unpacked = null);

/// <summary>A snapshot of the replay through <see cref="Through"/>, with its index (<see cref="Index"/>, the folder's
/// name below <c>index/</c>), to start from.</summary>
public sealed record PublishedBase(DateOnly Through, string Index, IReadOnlyList<PublishedFile> Files);

public sealed record PublishedDay(DateOnly Day, PublishedFile File);

/// <summary>What a published set holds, in <c>acoustid/manifest.json</c>: a base. <see cref="Days"/> is kept for the
/// format, and is empty: copies take each day after the base from AcoustID itself.</summary>
public sealed record PublishManifest(int Format, string Codec, DateTime Updated, string License, string Credit,
    PublishedBase? Base, IReadOnlyList<PublishedDay> Days)
{
    public const int CurrentFormat = 1;
    public const string FileName = "manifest.json";
    public const string LicenseName = "CC-BY-SA-3.0";
    public const string CreditText = "Data from AcoustID (https://acoustid.org) and its contributors, under CC BY-SA 3.0 " +
        "(https://creativecommons.org/licenses/by-sa/3.0/); the links to MusicBrainz under CC0. Converted to music-id's form " +
        "by music-id (https://github.com/strongthium/music-id); the converted data is under CC BY-SA 3.0 too.";
}

/// <summary>
/// Publishes the AcoustID data in music-id's own form, for other copies of music-id to start from instead of downloading
/// and replaying almost two decades of AcoustID's daily files; each day after it they take from AcoustID itself:
/// <list type="bullet">
/// <item>a base: the replay's tables, the fingerprint archive, the submitted tags, and the index, rolled in so it's as
/// of the same day. The tables that compress well are stored with Brotli; the archive and term lists, which don't,
/// as they are;</item>
/// <item><c>manifest.json</c>, with each file's size and SHA-256, and <c>NOTICE.txt</c>, the credit the license asks
/// for.</item>
/// </list>
/// The folder is uploaded as it is, by whatever means; nothing here sends anything anywhere.
/// </summary>
public static class AcoustIdPublisher
{
    /// <summary>
    /// Publishes a new base into <paramref name="output"/>, as of the last day replayed, unless the one there is already
    /// as of that day. Days aren't published: copies take each day after the base from AcoustID itself. An older base's
    /// folder is left where it is, for a copy still downloading it. Returns the manifest.
    /// </summary>
    public static PublishManifest Publish(string dataFolder, string output, Action<string>? progress = null, CancellationToken cancel = default)
    {
        var folder = Path.Combine(output, "acoustid");
        Directory.CreateDirectory(folder);
        var manifestPath = Path.Combine(folder, PublishManifest.FileName);
        var codec = FingerprintCodec.Default;
        var manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<PublishManifest>(File.ReadAllText(manifestPath), AcoustIdReplay.Json.Options)
              ?? throw new InvalidDataException("The published set's manifest is empty.")
            : null;
        if (manifest is not null && (manifest.Format != PublishManifest.CurrentFormat || manifest.Codec != codec.Id))
            throw new InvalidDataException("The published set was made by another version of music-id: publish into a new folder.");

        var through = AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(dataFolder))?.Through
            ?? throw new InvalidOperationException("Nothing has been replayed yet in " + dataFolder + ".");
        if (manifest?.Base is { } published && published.Through >= through)
        {
            progress?.Invoke($"The base published is already through {published.Through:yyyy-MM-dd}.");
            return manifest;
        }
        progress?.Invoke($"Writing the base, through {through:yyyy-MM-dd}…");
        var baseOf = WriteBase(dataFolder, folder, through, progress, cancel);

        var written = new PublishManifest(PublishManifest.CurrentFormat, codec.Id, DateTime.UtcNow, PublishManifest.LicenseName, PublishManifest.CreditText, baseOf, []);
        File.WriteAllText(Path.Combine(folder, "NOTICE.txt"), PublishManifest.CreditText + Environment.NewLine);
        File.WriteAllText(manifestPath + ".new", JsonSerializer.Serialize(written, AcoustIdReplay.Json.Options));
        File.Move(manifestPath + ".new", manifestPath, overwrite: true);

        // The newer base replaces the older one, now the manifest names it. A hard-linked archive file deleted here is
        // only the link: the data folder's own file stays.
        foreach (var older in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(older);
            if (name != $"base-{through:yyyy-MM-dd}" && (name.StartsWith("base-", StringComparison.Ordinal) || name == "days"))
            {
                progress?.Invoke($"Deleting the older {name}…");
                Directory.Delete(older, recursive: true);
            }
        }
        return written;
    }

    /// <summary>The replay's tables, archives and index as they are now, which have to be as of the same day: the patch
    /// in use is rolled in first.</summary>
    static PublishedBase WriteBase(string dataFolder, string folder, DateOnly through, Action<string>? progress, CancellationToken cancel)
    {
        var current = AcoustIdFolder.Current(dataFolder) ?? throw new InvalidOperationException("There's no AcoustID index to publish yet.");
        if (File.Exists(Path.Combine(current, AcoustIdPatchManifest.FileName)))
        {
            progress?.Invoke("Rolling the patch into the index first…");
            current = AcoustIdFolder.RollIn(dataFolder, null, cancel) ?? throw new InvalidOperationException("The patch in use couldn't be rolled in.");
        }
        var index = JsonSerializer.Deserialize<AcoustIdManifest>(File.ReadAllText(Path.Combine(current, AcoustIdManifest.FileName)), AcoustIdReplay.Json.Options)!;
        if (index.Through != through) throw new InvalidOperationException("The AcoustID index in use isn't as of the last day replayed: refresh first.");

        var root = AcoustIdFolder.Root(dataFolder);
        var name = $"base-{through:yyyy-MM-dd}";
        var target = Path.Combine(folder, name);
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        var files = new List<PublishedFile>();
        void Add(string source, string relative)
        {
            cancel.ThrowIfCancellationRequested();
            // Term lists and small files gain nothing from Brotli.
            bool pack = relative.EndsWith(".bin", StringComparison.Ordinal) && !relative.EndsWith("/terms.bin", StringComparison.Ordinal) && new FileInfo(source).Length >= 1 << 16;
            var stored = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar)) + (pack ? ".br" : "");
            Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
            if (pack) Pack(source, stored);
            // An archive segment is never written again once made, so on the same drive it's linked, not copied: the
            // 154 GB of fingerprints aren't stored twice. Anything that can still change is copied.
            else if (!(relative.StartsWith("archive/", StringComparison.Ordinal) && HardLink.TryCreate(stored, source)))
                File.Copy(source, stored, overwrite: true);
            files.Add(Describe(stored, $"{name}/{relative}{(pack ? ".br" : "")}", pack ? "br" : null, pack ? new FileInfo(source).Length : null) with { Path = relative });
            progress?.Invoke($"Base: {relative}");
        }

        foreach (var table in new[] { "tracks.bin", "fingerprints.bin", "links.bin", "track-tags.bin", "meta-locations.bin", "track-meta.bin", "track-updated.bin", "fingerprint-updated.bin", "progress.json" })
            if (File.Exists(Path.Combine(root, "state", table))) Add(Path.Combine(root, "state", table), "state/" + table);
        foreach (var segment in Archive.Segments(Path.Combine(root, "archive")))
            Add(Archive.SegmentPath(Path.Combine(root, "archive"), segment), "archive/" + Path.GetFileName(Archive.SegmentPath("", segment)));
        foreach (var segment in TagArchive.Segments(Path.Combine(root, "tags")))
            Add(TagArchive.SegmentPath(Path.Combine(root, "tags"), segment), "tags/" + Path.GetFileName(TagArchive.SegmentPath("", segment)));

        // The index's own files, and the term lists it reads from other folders, at the same places below index/.
        var indexName = Path.GetFileName(Path.TrimEndingDirectorySeparator(current));
        foreach (var file in Directory.EnumerateFiles(current))
            Add(file, $"index/{indexName}/{Path.GetFileName(file)}");
        foreach (var segment in index.SegmentsOf(indexName).Where(s => s.Folder != indexName))
            foreach (var list in new[] { "terms.bin", "counts.bin", "directory.bin" })
                Add(Path.Combine(AcoustIdStore.SegmentFolder(current, segment), list), $"index/{segment.Folder}/{list}");
        return new PublishedBase(through, indexName, files);
    }

    internal static void Pack(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using var encoder = new BrotliEncoder(quality: 6, window: 24);
        var read = new byte[1 << 20];
        var written = new byte[BrotliEncoder.GetMaxCompressedLength(read.Length)];
        int n;
        while ((n = input.Read(read, 0, read.Length)) > 0)
        {
            var left = read.AsSpan(0, n);
            while (left.Length > 0)
            {
                encoder.Compress(left, written, out int used, out int made, isFinalBlock: false);
                output.Write(written, 0, made);
                left = left[used..];
            }
        }
        while (true)
        {
            var status = encoder.Compress([], written, out _, out int made, isFinalBlock: true);
            output.Write(written, 0, made);
            if (status == System.Buffers.OperationStatus.Done) break;
        }
    }

    /// <summary>Unpacks a file stored with Brotli.</summary>
    public static void Unpack(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        brotli.CopyTo(output, 1 << 20);
    }

    static PublishedFile Describe(string path, string relative, string? packed, long? unpacked)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        var sha = Convert.ToHexStringLower(SHA256.HashData(file));
        return new PublishedFile(relative, file.Length, sha, packed, unpacked);
    }

    /// <summary>Where a file of the published set is stored, below <c>acoustid/</c>.</summary>
    public static string StoredPath(PublishedBase @base, PublishedFile file) =>
        $"base-{@base.Through.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}/{file.Path}{(file.Packed is "br" ? ".br" : "")}";
}
