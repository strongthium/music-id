using System.Globalization;
using System.Runtime.InteropServices;
using Strongthium.MusicId;
using Strongthium.MusicId.Fetch;

const string Usage = """
    music-id-fetch [options]
    music-id-fetch about | update [--yes] | help

    Downloads the MusicBrainz and AcoustID data sets that music-id uses, checks every file, and writes a line for each
    file checked, with the running total. Stopped (Ctrl+C), it keeps what it has, and running it again continues.
    Run again later, it fetches what's new: AcoustID's new days and MusicBrainz's newest export, which replaces the
    older one once it's complete.

      --data <folder>        where to download (default: ~/music-id-data)
      --musicbrainz <list>   MusicBrainz files, or "none"
                             (default: mbdump,mbdump-derived,mbdump-cover-art-archive)
      --acoustid <list>      AcoustID tables, or "none"
                             (default: fingerprint,track,track_fingerprint,track_mbid)
      --connections <n>      downloads at once from each server, 1 to 4 (default: 2)
      --recheck              check every file downloaded before again (it reads all of them)
      --list                 say what there is to download and how much, and download nothing
      --parts                the MusicBrainz files and AcoustID tables there are to choose from

    The data has licenses of its own, which go with it: music-id-fetch about lists them.
    """;

// Without an OpenSSL it can use, .NET doesn't throw at the first TLS connection: it stops the whole program, so this is
// asked before anything else.
if (OperatingSystem.IsLinux() && !(Environment.GetEnvironmentVariable("CLR_OPENSSL_VERSION_OVERRIDE") is { Length: > 0 }
    || new[] { "libssl.so.3", "libssl.so.1.1" }.Any(name => NativeLibrary.TryLoad(name, out _))))
{
    Console.Error.WriteLine("""
        This needs OpenSSL 3 (libssl.so.3), which .NET uses for HTTPS, and it isn't installed.
        Fedora 45 and later come with OpenSSL 4, which .NET can't use yet. Install OpenSSL 3 beside it:
          sudo dnf install openssl3-libs
        Fedora's own .NET (sudo dnf install dotnet-runtime-10.0) brings it with it.
        """);
    return 1;
}

Updater.Tidy();

var options = new FetchOptions();
string? command = null;
var yes = false;
var listOnly = false;
for (var i = 0; i < args.Length; i++)
{
    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value.");
    try
    {
        switch (args[i])
        {
            case "help" or "--help" or "-h": Console.WriteLine(Usage); return 0;
            case "about" or "update" when command is null && i == 0: command = args[i]; break;
            case "--yes" or "-y": yes = true; break;
            case "--data": options.DataFolder = Path.GetFullPath(Next()); break;
            case "--musicbrainz": options.MusicBrainz = List(Next()); break;
            case "--acoustid": options.AcoustId = List(Next()); break;
            case "--connections": options.Connections = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--recheck": options.Recheck = true; break;
            case "--list": listOnly = true; break;
            case "--parts": Parts(); return 0;
            default: throw new ArgumentException($"Unknown option: {args[i]}. music-id-fetch help lists them.");
        }
    }
    catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
    {
        Console.Error.WriteLine(exception.Message);
        return 2;
    }
}

if (command == "about") return await AboutCommand.AboutAsync(yes);
if (command == "update") return await AboutCommand.UpdateAsync(yes);
if (options.Problem() is { } problem)
{
    Console.Error.WriteLine(problem);
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, press) =>
{
    press.Cancel = true;
    if (!stop.IsCancellationRequested) Console.Error.WriteLine("Stopping: what's downloaded so far is kept.");
    stop.Cancel();
};
// A service manager stops it with SIGTERM: it stops the same way, keeping what it has.
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
{
    signal.Cancel = true;
    stop.Cancel();
});

var output = new Lock();
void Say(string text)
{
    lock (output) Console.WriteLine(text);
}
void Warn(string text)
{
    lock (output) Console.Error.WriteLine($"{Now()}  {text}");
}

using var http = FetchClient.Create(options.Connections);
Say($"music-id-fetch {Updater.RunningVersion.ToString(4)}, data folder {options.DataFolder}");

Catalog catalog;
try
{
    Directory.CreateDirectory(options.DataFolder);
    var reader = new CatalogReader(http, Endpoints.Public, TimeProvider.System);
    catalog = await reader.ReadAsync(options, null, stop.Token);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130;
}
catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException)
{
    Console.Error.WriteLine($"The lists of files couldn't be read: {Explain(exception)}");
    return 1;
}

Describe(catalog);
var fetcher = new Fetcher(http, options, catalog);
if (listOnly)
{
    ListOnly(fetcher, catalog);
    return 0;
}

fetcher.Note += Warn;
var width = Sizes.Count(catalog.Files.Count).Length;
fetcher.Verified += done => Say(
    $"{Now()}  {Sizes.Count(done.Verified).PadLeft(width)} of {Sizes.Count(done.Total)}  " +
    $"{Sizes.Count(done.Total - done.Verified).PadLeft(width)} left  " +
    $"{Sizes.Format(done.VerifiedBytes)} of {Sizes.Format(done.TotalBytes)}  " +
    $"{(done.Rechecked ? "rechecked" : "verified")}  {done.File.Path}  ({Sizes.Format(done.Size)})");

var result = await fetcher.RunAsync(stop.Token);
if (result.AlreadyHad > 0 && result.Verified == result.AlreadyHad && result.Failed.Count == 0 && result.Problem is null && !result.Stopped)
    Say("Every file was here and checked already.");

if (result.Problem is { } fatal)
{
    Console.Error.WriteLine(fatal);
    Say($"{Sizes.Count(result.Verified)} of {Sizes.Count(result.Total)} files verified.");
    return 1;
}
foreach (var (file, reason) in result.Failed) Console.Error.WriteLine($"Not downloaded: {file.Path}: {reason}");
if (result.Stopped)
{
    Say($"Stopped: {Sizes.Count(result.Verified)} of {Sizes.Count(result.Total)} files verified. What was half done is kept: run it again to continue.");
    return 130;
}
if (result.Failed.Count > 0)
{
    Say($"{Sizes.Count(result.Verified)} of {Sizes.Count(result.Total)} files verified; {Sizes.Count(result.Failed.Count)} couldn't be downloaded. Run it again later to try them once more.");
    return 1;
}
Say($"Done: all {Sizes.Count(result.Total)} files verified ({Sizes.Format(catalog.KnownBytes)}).");
return 0;

static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

static List<string> List(string value) => value.Equals("none", StringComparison.OrdinalIgnoreCase)
    ? []
    : [.. value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

static string Explain(Exception exception) => exception switch
{
    OperationCanceledException => "the server took too long to answer.",
    HttpRequestException { StatusCode: null, InnerException: { } inner } => inner.Message,
    _ => exception.Message,
};

void Describe(Catalog catalog)
{
    var mb = catalog.Files.Where(file => file.Source == Source.MusicBrainz).ToList();
    var acoustId = catalog.Files.Where(file => file.Source == Source.AcoustId).ToList();
    if (mb.Count > 0) Say($"MusicBrainz export {catalog.Export}: {Files(mb.Count)}, {Sizes.Format(mb.Sum(file => file.Size ?? 0))}");
    if (acoustId.Count > 0) Say($"AcoustID, {options.AcoustId.Count} tables through {catalog.AcoustIdThrough:yyyy-MM-dd}: {Files(acoustId.Count)}, {Sizes.Format(acoustId.Sum(file => file.Size ?? 0))}");
}

void ListOnly(Fetcher fetcher, Catalog catalog)
{
    var missing = catalog.Files.Where(file => !File.Exists(fetcher.LocalPath(file))).ToHashSet();
    var partly = missing.Sum(file => File.Exists(fetcher.LocalPath(file) + ".part") ? new FileInfo(fetcher.LocalPath(file) + ".part").Length : 0);
    Say($"Here already: {Sizes.Count(catalog.Files.Count - missing.Count)} of {Sizes.Count(catalog.Files.Count)} files.");
    Say($"To download: {Files(missing.Count)}, {Sizes.Format(Math.Max(0, missing.Sum(file => file.Size ?? 0) - partly))}.");
    foreach (var group in catalog.Files.GroupBy(file => (file.Source, file.Part)))
    {
        var left = group.Count(file => missing.Contains(file));
        Say($"  {(group.Key.Source == Source.MusicBrainz ? "MusicBrainz" : "AcoustID"),-12} {group.Key.Part,-26} {Files(group.Count()),12}  {Sizes.Format(group.Sum(file => file.Size ?? 0)),9}  {Sizes.Count(left),8} to download");
    }
    try
    {
        var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(options.DataFolder)! : options.DataFolder);
        Say($"Free there: {Sizes.Format(drive.AvailableFreeSpace)}.");
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
    {
        // The free space isn't shown when it can't be read.
    }
}

static void Parts()
{
    Console.WriteLine("MusicBrainz files (--musicbrainz), * is the default, what music-id uses:");
    foreach (var part in DataSets.MusicBrainzParts) Console.WriteLine($"  {(part.UsedByMusicId ? "*" : " ")} {part.Name,-26} {part.Description}");
    Console.WriteLine();
    Console.WriteLine("AcoustID tables (--acoustid):");
    foreach (var part in DataSets.AcoustIdParts) Console.WriteLine($"  {(part.UsedByMusicId ? "*" : " ")} {part.Name,-26} {part.Description}");
}

static string Files(int count) => count == 1 ? "1 file" : $"{Sizes.Count(count)} files";
