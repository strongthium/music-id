using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Strongthium.MusicId.Fetch;

/// <summary>
/// One file to download: where from, where to (relative to the data folder, with forward slashes), how big it is when
/// known, and the SHA-256 it has to match when the source publishes one. <paramref name="Part"/> is the MusicBrainz file
/// or AcoustID table it belongs to.
/// </summary>
public sealed record RemoteFile(Source Source, string Name, Uri Url, string Path, long? Size, string? Sha256, string Part, DateOnly? Day);

/// <summary>Everything to download: the MusicBrainz export's files, then AcoustID's files day by day.</summary>
public sealed record Catalog(string? Export, DateOnly? AcoustIdThrough, IReadOnlyList<RemoteFile> Files)
{
    public long KnownBytes => Files.Sum(file => file.Size ?? 0);
}

/// <summary>
/// Reads what the two servers have. MusicBrainz: <c>LATEST</c> names the newest export, whose <c>SHA256SUMS</c> lists
/// its files. AcoustID: every month has an <c>index.json</c> with each file's name and size. A month's list is kept in
/// the data folder, and read again from the server only while the month isn't long over, so that reading the whole
/// list again later is a few requests, not two hundred.
/// </summary>
public sealed partial class CatalogReader(HttpClient http, Endpoints endpoints, TimeProvider clock)
{
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(60);

    /// <summary>A month's list is taken as final once the month has been over this long.</summary>
    private const int SettledDays = 3;

    public const string IndexFile = "index.json";

    public async Task<Catalog> ReadAsync(FetchOptions options, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var files = new List<RemoteFile>();
        string? export = null;
        if (options.MusicBrainz.Count > 0)
        {
            progress?.Report("Asking MusicBrainz for its latest export…");
            export = await LatestExportAsync(cancel);
            files.AddRange(await MusicBrainzFilesAsync(export, options.MusicBrainz, cancel));
        }

        DateOnly? through = null;
        if (options.AcoustId.Count > 0)
        {
            var acoustId = await AcoustIdFilesAsync(options.DataFolder, options.AcoustId, progress, cancel);
            files.AddRange(acoustId);
            through = acoustId.Count > 0 ? acoustId.Max(file => file.Day) : null;
        }
        return new Catalog(export, through, files);
    }

    /// <summary>The newest export's folder name, such as <c>20261205-002220</c>.</summary>
    public async Task<string> LatestExportAsync(CancellationToken cancel)
    {
        var latest = (await GetStringAsync(new Uri(endpoints.MusicBrainz, "LATEST"), cancel)).Trim();
        if (!ExportName().IsMatch(latest)) throw new InvalidDataException($"MusicBrainz's LATEST holds \"{Shorten(latest)}\", not an export's name.");
        return latest;
    }

    private async Task<List<RemoteFile>> MusicBrainzFilesAsync(string export, IReadOnlyList<string> wanted, CancellationToken cancel)
    {
        var folder = new Uri(endpoints.MusicBrainz, export + "/");
        var sums = ParseSums(await GetStringAsync(new Uri(folder, "SHA256SUMS"), cancel));
        var files = new List<RemoteFile>();
        foreach (var part in DataSets.MusicBrainzParts.Where(part => wanted.Contains(part.Name)))
        {
            var name = part.Name + ".tar.bz2";
            if (!sums.TryGetValue(name, out var sha)) throw new InvalidDataException($"MusicBrainz's export {export} has no {name}.");
            var url = new Uri(folder, name);
            files.Add(new RemoteFile(Source.MusicBrainz, name, url, $"musicbrainz/{export}/{name}", await SizeAsync(url, cancel), sha, part.Name, null));
        }
        return files;
    }

    private async Task<List<RemoteFile>> AcoustIdFilesAsync(string dataFolder, IReadOnlyList<string> wanted, IProgress<string>? progress, CancellationToken cancel)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var order = DataSets.AcoustIdParts.Select(part => part.Name).Where(wanted.Contains).ToList();
        var files = new List<RemoteFile>();
        for (var month = new DateOnly(endpoints.AcoustIdFirstDay.Year, endpoints.AcoustIdFirstDay.Month, 1); month <= today; month = month.AddMonths(1))
        {
            var folder = $"{month:yyyy}/{month:yyyy-MM}";
            var kept = System.IO.Path.Combine(dataFolder, "acoustid", month.ToString("yyyy", CultureInfo.InvariantCulture), month.ToString("yyyy-MM", CultureInfo.InvariantCulture), IndexFile);
            var settled = month.AddMonths(1).AddDays(SettledDays) <= today;
            string? json = settled && File.Exists(kept) ? await File.ReadAllTextAsync(kept, cancel) : null;
            if (json is null)
            {
                progress?.Report($"Reading AcoustID's list for {month:yyyy-MM}…");
                json = await GetStringOrNullAsync(new Uri(endpoints.AcoustId, folder + "/" + IndexFile), cancel);
                if (json is null) continue;
                ParseIndex(json); // Only a list that can be read is kept.
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(kept)!);
                await File.WriteAllTextAsync(kept + ".new", json, cancel);
                File.Move(kept + ".new", kept, overwrite: true);
            }

            var monthFiles = new List<RemoteFile>();
            foreach (var (name, size) in ParseIndex(json))
            {
                var match = DailyFile().Match(name);
                if (!match.Success) continue;
                var table = match.Groups["table"].Value;
                if (!order.Contains(table)) continue;
                if (!DateOnly.TryParseExact(match.Groups["day"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                if (day < endpoints.AcoustIdFirstDay || day.Year != month.Year || day.Month != month.Month) continue;
                monthFiles.Add(new RemoteFile(Source.AcoustId, name, new Uri(endpoints.AcoustId, folder + "/" + name), $"acoustid/{folder}/{name}", size, null, table, day));
            }
            files.AddRange(monthFiles.OrderBy(file => file.Day).ThenBy(file => order.IndexOf(file.Part)));
        }
        return files;
    }

    /// <summary>AcoustID's own files for the days from <paramref name="from"/> to <paramref name="until"/>, of the tables
    /// music-id replays, in order. Only those days' months are asked for, and their lists aren't kept: this is for a copy
    /// that takes the published data and needs only the last few days of AcoustID's own.</summary>
    public async Task<List<RemoteFile>> AcoustIdFilesAsync(DateOnly from, DateOnly until, CancellationToken cancel)
    {
        var order = DataSets.DefaultAcoustId.ToList();
        var files = new List<RemoteFile>();
        for (var month = new DateOnly(from.Year, from.Month, 1); month <= until; month = month.AddMonths(1))
        {
            var folder = $"{month:yyyy}/{month:yyyy-MM}";
            if (await GetStringOrNullAsync(new Uri(endpoints.AcoustId, folder + "/" + IndexFile), cancel) is not { } json) continue;
            foreach (var (name, size) in ParseIndex(json))
            {
                var match = DailyFile().Match(name);
                if (!match.Success || !order.Contains(match.Groups["table"].Value)) continue;
                if (!DateOnly.TryParseExact(match.Groups["day"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                if (day < from || day > until || day.Year != month.Year || day.Month != month.Month) continue;
                files.Add(new RemoteFile(Source.AcoustId, name, new Uri(endpoints.AcoustId, folder + "/" + name), $"acoustid/{folder}/{name}", size, null, match.Groups["table"].Value, day));
            }
        }
        return [.. files.OrderBy(file => file.Day).ThenBy(file => order.IndexOf(file.Part))];
    }

    /// <summary>A month's <c>index.json</c>:<c>[{"name": "...", "size": 123}, ...]</c>. Folders have no size, and are
    /// left out.</summary>
    public static List<(string Name, long Size)> ParseIndex(string json)
    {
        var entries = new List<(string, long)>();
        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.TryGetProperty("name", out var name) && name.GetString() is { } text
                    && entry.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) && bytes >= 0)
                    entries.Add((text, bytes));
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("AcoustID's list of files couldn't be read.", exception);
        }
        return entries;
    }

    /// <summary>A SHA256SUMS file: <c>hash *name</c> or <c>hash  name</c>, a line each.</summary>
    public static Dictionary<string, string> ParseSums(string text)
    {
        var sums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && Sha256Hex().IsMatch(parts[0])) sums[parts[1].TrimStart('*')] = parts[0].ToLowerInvariant();
        }
        return sums;
    }

    private async Task<long?> SizeAsync(Uri url, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(AskTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
    }

    private async Task<string> GetStringAsync(Uri url, CancellationToken cancel) =>
        await GetStringOrNullAsync(url, cancel) ?? throw new HttpRequestException($"{url} isn't there (404).", null, HttpStatusCode.NotFound);

    private async Task<string?> GetStringOrNullAsync(Uri url, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(AskTimeout);
        using var response = await http.GetAsync(url, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{url.Host} answered {(int)response.StatusCode} {response.ReasonPhrase} for {url.AbsolutePath}.", null, response.StatusCode);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex ExportName();

    [GeneratedRegex(@"^(?<day>\d{4}-\d{2}-\d{2})-(?<table>[a-z_]+)-update\.jsonl\.gz$")]
    private static partial Regex DailyFile();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    /// <summary>Whether a folder name is an export's, such as <c>20261205-002220</c>.</summary>
    public static bool IsExportName(string name) => ExportName().IsMatch(name);
}
