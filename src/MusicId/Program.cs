using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Strongthium.MusicId;

const string Usage = """
    music-id [serve] [settings]
    music-id status [settings]
    music-id service install [settings] | service uninstall [--data <folder>] [--yes]
    music-id about | update [--yes] | help

    A song identification server: an HTTP API that answers from MusicBrainz and AcoustID data kept on this computer.

      serve              answers on 127.0.0.1:7845 until it's stopped (Ctrl+C, or its service). The default.
      status             the running copy's status: its version, its data, and whether it's ready
      service install    sets music-id up as a service that starts with the machine, with the settings given
                         saved in its music-id.json: systemd on Linux (as root), a Windows service (as an
                         administrator)
      service uninstall  takes the service and the program away, and asks before it deletes the data
      about              who makes music-id, the data's licenses, and whether there's a newer version
      update             installs the newer version, when there is one (asks first, unless --yes)

    Settings, kept in music-id.json in the data folder under the same names. Given here, they win for this run; a
    first start writes the file with them.
      --data <folder>         the data folder (default: %ProgramData%\music-id on Windows; on Linux
                              /var/lib/music-id as root, ~/.local/share/music-id otherwise)
      --listen <address>      where to answer: 127.0.0.1:7845 (the default), [::1]:7845, localhost:7845, or
                              *:7845 for every address. Anything but this computer needs a key
      --key <key>             an API key of 16 characters or more, which every request then sends in the
                              X-Api-Key header. --key none takes it away
      --refresh-days <days>   when to look for MusicBrainz's new export: wed,sat (the default), other days,
                              daily or never. AcoustID's new data is looked for daily
      --auto-update [on|off]  install new versions by itself (default: off, and they're reported in the status)

    The data has licenses of its own, which go with it: music-id about lists them.
    """;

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
            case "serve" or "status" or "about" or "update" when i == 0: command = args[i]; break;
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
    var data = switches.Data ?? Settings.DefaultDataFolder();
    Settings settings;
    try
    {
        Directory.CreateDirectory(data);
        settings = Settings.Load(data);
        var firstStart = !File.Exists(settings.FilePath);
        switches.ApplyTo(settings);
        if (settings.Problem() is { } problem) return Fail(problem, 2);
        if (firstStart) settings.Save();
    }
    catch (SettingsException exception)
    {
        return Fail(exception.Message, 2);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        return Fail($"The data folder, {data}, can't be used: {exception.Message}", 1);
    }

    using var folderLock = FolderLock.TryTake(data);
    if (folderLock is null) return Fail($"Another music-id is using {data} already, and only one can at a time.", 1);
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
    logger.LogInformation("music-id {Version} answering on {Url}, with its data in {Data}", Updater.RunningVersion.ToString(4), string.Join(", ", app.Urls), settings.DataFolder);
    if (!state.Data.Ready) logger.LogInformation("Not ready: {Message}", state.Data.Build?.Message);

    using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, app.Lifetime.ApplicationStopping);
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
