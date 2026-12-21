using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Strongthium.MusicId;

const string Usage = """
    music-id [serve] [settings]
    music-id status [settings]
    music-id settings [settings] | refresh [settings]
    music-id publish <folder> [--upload] [--upload-settings <file>] [settings]
    music-id upload <folder> [--upload-settings <file>] [settings] | upload --write-upload-settings [<file>]
    music-id service install [settings] | service uninstall [--data <folder>] [--yes]
    music-id about | update [--yes] | version | help

    A song identification server: an HTTP API that answers from MusicBrainz and AcoustID data kept on this computer.

      serve              answers on 127.0.0.1:7845 until it's stopped (Ctrl+C, or its service). The default.
      status             the running copy's status: its version, its data, and whether it's ready
      settings           the settings in use; with settings given, saves them in music-id.json
      refresh            refreshes the data now: asks the copy that's running, or downloads and builds what's
                         newer, then stops
      publish            writes a base of the AcoustID data in music-id's own form into <folder>, as of the
                         last day replayed, for other copies to start from (--acoustid-from); they take each
                         day after it from AcoustID. A newer base replaces the older one. Needs music-id
                         stopped. With --upload, uploads what's new afterwards
      upload             sends the files of <folder> that the bucket doesn't have yet, each readable by
                         anyone, the manifest last; once anyone can read them all, deletes the older base.
                         The bucket's address and keys are in upload.json in the data folder, or the file
                         --upload-settings names; --write-upload-settings writes an empty one to fill in
      service install    sets music-id up as a service that starts with the machine, with the settings given
                         saved in its music-id.json: systemd on Linux (as root), a Windows service (as an
                         administrator)
      service uninstall  takes the service and the program away, and asks before it deletes the data
      about              who makes music-id, the data's licenses, and whether there's a newer version
      update             installs the newer version, when there is one (asks first, unless --yes).
                         --update is the same
      version            the version of this copy (--version is the same)

    Settings, kept in music-id.json in the data folder under the same names. Given here, they win for this run; a
    first start writes the file with them.
      --data <folder>         the data folder (default: %ProgramData%\music-id on Windows; on Linux
                              /var/lib/music-id as root, ~/.local/share/music-id otherwise)
      --downloads <folder>    where the downloaded data sets are, as music-id-fetch lays them out, so a
                              folder music-id-fetch downloads into can be used (default: downloads in the
                              data folder). --downloads default goes back to that
      --listen <address>      where to answer: 127.0.0.1:7845 (the default), [::1]:7845, localhost:7845, or
                              *:7845 for every address. Anything but this computer needs a key
      --key <key>             an API key of 16 characters or more, which every request then sends in the
                              X-Api-Key header. --key none takes it away
      --acoustid-from <from>  where to take the AcoustID base published with music-id publish from: an address
                              like https://example.org/music-id/, or a folder (default: Strongthium's, at
                              https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/). --acoustid-from none
                              replays AcoustID's own daily files from the downloads instead, and
                              --acoustid-from default goes back to Strongthium's. Each day after the base
                              comes from AcoustID itself
      --refresh-days <days>   when to look for MusicBrainz's new export: wed,sat (the default), other days,
                              daily or never. AcoustID's new data is looked for daily
      --auto-update [on|off]  install new versions by itself (default: off, and they're reported in the status)

    The data has licenses of its own, which go with it: music-id about lists them.
    """;

// The version alone, before anything is checked, so that it answers on any machine.
if (args is ["version" or "--version"])
{
    Console.WriteLine($"music-id {Updater.RunningVersion.ToString(4)}");
    return 0;
}

if (Platform.OpenSslProblem() is { } noOpenSsl)
{
    Console.Error.WriteLine(noOpenSsl);
    return 1;
}

Updater.Tidy();

var switches = new SettingsSwitches();
var command = "serve";
string? action = null;
var yes = false;
var asService = false;
var publishUpload = false;
var writeUploadSettings = false;
string? uploadSettings = null;
for (var i = 0; i < args.Length; i++)
{
    try
    {
        if (switches.TryTake(args, ref i)) continue;
        switch (args[i])
        {
            case "help" or "--help" or "-h": Console.WriteLine(Usage); return 0;
            case "--yes" or "-y": yes = true; break;
            case "--service": asService = true; break;
            case "--update": command = "update"; break;
            case "serve" or "status" or "settings" or "refresh" or "about" or "update" when i == 0: command = args[i]; break;
            case "publish" when i == 0:
                command = "publish";
                action = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : throw new ArgumentException("publish is followed by the folder to publish into.");
                break;
            case "--upload" when command == "publish": publishUpload = true; break;
            case "upload" when i == 0:
                command = "upload";
                if (i + 1 < args.Length && args[i + 1] == "--write-upload-settings")
                {
                    i++;
                    writeUploadSettings = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) uploadSettings = args[++i];
                }
                else action = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : throw new ArgumentException("upload is followed by the folder music-id publish wrote, or --write-upload-settings.");
                break;
            case "--upload-settings" when command is "publish" or "upload":
                uploadSettings = i + 1 < args.Length ? args[++i] : throw new ArgumentException("--upload-settings is followed by the file.");
                break;
            case "service" when i == 0:
                command = "service";
                action = i + 1 < args.Length ? args[++i] : null;
                if (action is not ("install" or "uninstall")) throw new ArgumentException("service is followed by install or uninstall.");
                break;
            default: throw new ArgumentException($"Unknown option: {args[i]}. music-id help lists them.");
        }
    }
    catch (ArgumentException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 2;
    }
}

var about = new AboutCommand("music-id", "a song identification server, answering from MusicBrainz and AcoustID data on this computer", $"""
    The data and its licenses. A data license goes with the data, not with the program that serves it:
    music-id's MIT license covers its code only, and using the data within its licenses is up to you.
    music-id's answers say which licenses they hold, and /v1/status gives the credits. music-id isn't made
    by MetaBrainz or AcoustID.

    {DataSources.Listing}
    """, afterUpdate: "A music-id that's running as a service goes on running the old version until it's restarted: systemctl restart music-id, or sc.exe stop music-id and sc.exe start music-id.");

switch (command)
{
    case "about": return await about.AboutAsync(yes);
    case "update": return await about.UpdateAsync(yes);
    case "service" when action == "install": return await Installer.InstallAsync(switches);
    case "service": return Installer.Uninstall(switches, yes);
    case "status": return await StatusCommand.RunAsync(StatusSettings());
    case "settings": return SettingsCommand();
    case "refresh": return await RefreshAsync();
    case "publish":
        var published = Publish(action!);
        return published != 0 || !publishUpload ? published : await UploadAsync(action!);
    case "upload" when writeUploadSettings:
        return WriteUploadSettings();
    case "upload": return await UploadAsync(action!);
}

// serve
if (asService && !OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("--service is for Windows' service manager. Under systemd, music-id serve runs as it is.");
    return 2;
}
// The service manager is answered first, so that a setting it can't start with is a failure it hears about at once.
if (asService && OperatingSystem.IsWindows()) return WindowsService.Run(stop => StartAsync(stop, LogTo.EventLog));

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, press) =>
{
    press.Cancel = true;
    stopping.Cancel();
};
// A service manager stops it with SIGTERM: it stops the same way.
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
{
    signal.Cancel = true;
    stopping.Cancel();
});
return await StartAsync(stopping.Token, Environment.GetEnvironmentVariable("INVOCATION_ID") is { Length: > 0 } ? LogTo.Systemd : LogTo.Console);

async Task<int> StartAsync(CancellationToken stop, LogTo log)
{
    if (LoadSettings(out var settings) is var code and not 0) return code;
    using var folderLock = FolderLock.TryTake(settings.DataFolder);
    if (folderLock is null) return Fail($"Another music-id is using {settings.DataFolder} already, and only one can at a time.", 1);
    return await ServeAsync(settings, stop, log);
}

async Task<int> ServeAsync(Settings settings, CancellationToken stop, LogTo log)
{
    var state = new ServerState();
    await using var app = ApiServer.Build(settings, state, log);
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("music-id");
    try
    {
        await app.StartAsync(stop);
    }
    catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
    {
        logger.LogCritical("music-id can't answer on {Listen}: {Message} Another program may have that port: give another with --listen.", settings.Listen, exception.Message);
        return 1;
    }
    catch (OperationCanceledException)
    {
        return 0;
    }
    logger.LogInformation("music-id {Version} answering on {Url}, with its data in {Data} and its downloads in {Downloads}", Updater.RunningVersion.ToString(4), string.Join(", ", app.Urls), settings.DataFolder, settings.DownloadsFolder);
    using var data = new DataManager(settings, state, logger);
    data.Load();
    if (!state.Data.Ready) logger.LogInformation("Not ready: {Message}", state.Data.Build?.Message);

    using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, app.Lifetime.ApplicationStopping);
    var keeping = data.RunAsync(either.Token);

    // A newer version: reported, and with --auto-update installed; under a service manager the server then stops to be
    // started again on it.
    var updater = about.NewUpdater();
    var restartForUpdate = false;
    var checking = new UpdateChecker(settings, state, logger, updater.LatestAsync,
            (release, cancel) => updater.InstallAsync(release, Environment.ProcessPath ?? throw new InvalidOperationException("music-id can't tell where its program file is."), cancel: cancel),
            underServiceManager: log is LogTo.EventLog or LogTo.Systemd)
        .RunAsync(() =>
        {
            restartForUpdate = true;
            app.Lifetime.StopApplication();
        }, either.Token);
    try
    {
        await Task.Delay(Timeout.Infinite, either.Token);
    }
    catch (OperationCanceledException)
    {
        // Told to stop.
    }
    logger.LogInformation("Stopping.");
    await app.StopAsync(CancellationToken.None);
    await keeping;
    await checking;
    return restartForUpdate ? UpdateChecker.RestartCode : 0;
}

// The settings for serve and refresh: the data folder's file, with the switches on top, written on the first start.
int LoadSettings(out Settings settings)
{
    var data = switches.Data ?? Settings.DefaultDataFolder();
    settings = null!;
    try
    {
        Directory.CreateDirectory(data);
        settings = Settings.Load(data);
        var firstStart = !File.Exists(settings.FilePath);
        switches.ApplyTo(settings);
        if (settings.Problem() is { } problem) return Fail(problem, 2);
        if (firstStart) settings.Save();
        return 0;
    }
    catch (SettingsException exception)
    {
        return Fail(exception.Message, 2);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        return Fail($"The data folder, {data}, can't be used: {exception.Message}", 1);
    }
}

// settings: what's in use, and with settings given, saves them.
int SettingsCommand()
{
    var folder = switches.Data ?? Settings.DefaultDataFolder();
    Settings found;
    try
    {
        found = Settings.Load(folder);
        if (switches.ChangesFile)
        {
            switches.ApplyTo(found);
            if (found.Problem() is { } problem)
            {
                Console.Error.WriteLine(problem);
                return 2;
            }
            found.Save();
            Console.WriteLine($"Saved in {found.FilePath}. A music-id that's running takes them when it starts again.");
            Console.WriteLine();
        }
    }
    catch (SettingsException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 2;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"{Path.Combine(folder, Settings.FileName)} can't be {(switches.ChangesFile ? "written" : "read")} here: {exception.Message} The service's data folder needs root, or an administrator.");
        return 1;
    }
    Console.WriteLine($"Data folder    {found.DataFolder}");
    Console.WriteLine($"Settings file  {found.FilePath}{(File.Exists(found.FilePath) ? "" : " (not written yet: these are the defaults)")}");
    Console.WriteLine($"Downloads      {found.DownloadsFolder}{(found.Downloads is null ? " (the default)" : "")}");
    Console.WriteLine($"AcoustID from  {found.AcoustIdFrom switch
    {
        null => "AcoustID's own daily files in the downloads",
        Settings.DefaultAcoustIdFrom => $"{Settings.DefaultAcoustIdFrom} (Strongthium's, the default)",
        var from => from,
    }}");
    Console.WriteLine($"Listen         {found.Listen}");
    Console.WriteLine($"API key        {(found.Key is null ? "none" : "set")}");
    Console.WriteLine($"Refresh days   {Settings.DaysText(found.RefreshDays)} (MusicBrainz; AcoustID daily)");
    Console.WriteLine($"Auto-update    {(found.AutoUpdate ? "on" : "off")}");
    return 0;
}

// refresh: asks the copy that's running to refresh now; with none running, refreshes here (downloading a newer MusicBrainz
// export into the data folder's own downloads, and building whatever is newer), then stops.
async Task<int> RefreshAsync()
{
    if (LoadSettings(out var settings) is var code and not 0) return code;
    using var folderLock = FolderLock.TryTake(settings.DataFolder);
    if (folderLock is null) return await StatusCommand.AskToRefreshAsync(settings);

    using var stopping = new CancellationTokenSource();
    Console.CancelKeyPress += (_, press) =>
    {
        press.Cancel = true;
        stopping.Cancel();
    };
    using var logging = LoggerFactory.Create(builder => ApiServer.ConsoleLog(builder, systemd: false));
    var logger = logging.CreateLogger("music-id");
    var state = new ServerState();
    using var data = new DataManager(settings, state, logger);
    data.Load();
    if (await data.RefreshAsync(force: true, stopping.Token)) return 0;
    if (stopping.IsCancellationRequested) return 130;
    if (state.Data.LastRefresh is { Ok: false }) return 1;
    Console.WriteLine(state.MusicBrainz is null && state.AcoustId is null
        ? $"There's nothing to build from in {settings.DownloadsFolder} yet."
        : $"The data is up to date: MusicBrainz export {state.MusicBrainz?.Manifest.Export ?? "(none)"}, AcoustID through {(state.AcoustId is { } a ? a.Manifest.Through.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "(none)")}.");
    return 0;
}

int Publish(string output)
{
    if (LoadSettings(out var settings) is var code and not 0) return code;
    using var folderLock = FolderLock.TryTake(settings.DataFolder);
    if (folderLock is null)
    {
        Console.Error.WriteLine($"music-id is running with {settings.DataFolder}: stop it first, so the AcoustID data stays still while it's published.");
        return 1;
    }
    using var stopping = new CancellationTokenSource();
    Console.CancelKeyPress += (_, press) =>
    {
        press.Cancel = true;
        stopping.Cancel();
    };
    try
    {
        var manifest = Strongthium.MusicId.AcoustId.AcoustIdPublisher.Publish(settings.DataFolder, Path.GetFullPath(output),
            message => Console.WriteLine(message), stopping.Token);
        Console.WriteLine($"Published into {Path.GetFullPath(output)}: the base through {manifest.Base!.Through:yyyy-MM-dd} ({manifest.Base.Files.Sum(f => f.Bytes) / 1e9:0.0} GB).");
        return 0;
    }
    catch (OperationCanceledException)
    {
        return 130;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Publishing failed: {exception.Message}");
        return 1;
    }
}

// upload: the files of a published set that the bucket doesn't have yet. The address and keys are in a file of their
// own, never in music-id.json, so a schedule can run it without anyone typing them.
async Task<int> UploadAsync(string folder)
{
    if (LoadSettings(out var settings) is var code and not 0) return code;
    var path = Path.GetFullPath(uploadSettings ?? Path.Combine(settings.DataFolder, Strongthium.MusicId.Upload.UploadTarget.FileName));
    Strongthium.MusicId.Upload.UploadTarget target;
    try
    {
        target = Strongthium.MusicId.Upload.UploadTarget.Load(path);
    }
    catch (SettingsException exception)
    {
        return Fail(exception.Message, 2);
    }
    using var stopping = new CancellationTokenSource();
    Console.CancelKeyPress += (_, press) =>
    {
        press.Cancel = true;
        stopping.Cancel();
    };
    using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    http.DefaultRequestHeaders.UserAgent.ParseAdd($"music-id/{typeof(Settings).Assembly.GetName().Version}");
    try
    {
        await new Strongthium.MusicId.Upload.PublishedUpload(target, http)
            .RunAsync(Path.GetFullPath(folder), message => Console.WriteLine(message), stopping.Token);
        return 0;
    }
    catch (OperationCanceledException)
    {
        return 130;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Uploading failed: {exception.Message}");
        return 1;
    }
}

int WriteUploadSettings()
{
    var path = uploadSettings;
    if (path is null)
    {
        if (LoadSettings(out var settings) is var code and not 0) return code;
        path = Path.Combine(settings.DataFolder, Strongthium.MusicId.Upload.UploadTarget.FileName);
    }
    try
    {
        Strongthium.MusicId.Upload.UploadTarget.WriteEmpty(Path.GetFullPath(path));
    }
    catch (SettingsException exception)
    {
        return Fail(exception.Message, 1);
    }
    Console.WriteLine($"Wrote {Path.GetFullPath(path)}: fill in \"to\" (the bucket's https:// address), \"access-key\" and \"secret-key\", and \"region\" when the address doesn't say it.");
    return 0;
}

// status asks the copy that's running: where it listens, and its key, come from the switches or from its file, when that
// can be read here.
Settings StatusSettings()
{
    var folder = switches.Data ?? Settings.DefaultDataFolder();
    Settings found;
    try
    {
        found = Settings.Load(folder);
    }
    catch (Exception exception) when (exception is SettingsException or IOException or UnauthorizedAccessException)
    {
        found = new Settings { DataFolder = folder };
    }
    switches.ApplyTo(found);
    if (!ListenAddress.TryParse(found.Listen, out _)) found.Listen = Settings.DefaultListen;
    return found;
}

// Said on the console, and in the event log when it's a Windows service, where nobody sees the console.
int Fail(string message, int code)
{
    Console.Error.WriteLine(message);
    if (asService && OperatingSystem.IsWindows())
    {
        try
        {
            System.Diagnostics.EventLog.WriteEntry(Installer.ServiceName, message, System.Diagnostics.EventLogEntryType.Error);
        }
        catch (Exception)
        {
            // Without its event source, there's nowhere else to say it.
        }
    }
    return code;
}
