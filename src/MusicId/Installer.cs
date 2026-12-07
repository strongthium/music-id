using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Strongthium.MusicId;

/// <summary>
/// <c>service install</c> and <c>service uninstall</c>: music-id as a service that starts with the machine. On Linux a
/// systemd unit running as its own <c>music-id</c> account, with its data in /var/lib/music-id; on Windows a service
/// running as its own virtual account (NT SERVICE\music-id), with its data in %ProgramData%\music-id. Both need root or
/// an administrator, and say so when they don't have one.
/// </summary>
internal static class Installer
{
    public const string ServiceName = "music-id";
    public const string LinuxFolder = "/opt/music-id";
    public const string LinuxProgram = "/opt/music-id/music-id";
    public const string LinuxLink = "/usr/local/bin/music-id";
    public const string LinuxUnit = "/etc/systemd/system/music-id.service";
    private const string Account = "music-id";
    private const string WindowsAccount = @"NT SERVICE\music-id";

    private static string WindowsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Strongthium", "music-id");
    private static string WindowsProgram => Path.Combine(WindowsFolder, "music-id.exe");

    /// <summary>Something that stops an install or uninstall, said in words.</summary>
    private sealed class Failed(string message) : Exception(message);

    public static async Task<int> InstallAsync(SettingsSwitches switches)
    {
        if (Problem(install: true) is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 1;
        }
        try
        {
            if (OperatingSystem.IsWindows()) return await InstallOnWindowsAsync(switches);
            if (OperatingSystem.IsLinux()) return await InstallOnLinuxAsync(switches);
            return 1;
        }
        catch (Exception exception) when (exception is Failed or IOException or UnauthorizedAccessException or Win32Exception or TimeoutException or SettingsException)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    public static int Uninstall(SettingsSwitches switches, bool yes)
    {
        if (Problem(install: false) is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 1;
        }
        try
        {
            if (OperatingSystem.IsWindows()) return UninstallOnWindows(switches, yes);
            if (OperatingSystem.IsLinux()) return UninstallOnLinux(switches, yes);
            return 1;
        }
        catch (Exception exception) when (exception is Failed or IOException or UnauthorizedAccessException or Win32Exception or TimeoutException)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    /// <summary>Why this can't be done from here, if it can't.</summary>
    private static string? Problem(bool install)
    {
        var what = install ? "service install" : "service uninstall";
        if (install && Path.GetFileNameWithoutExtension(Environment.ProcessPath) is null or "dotnet")
            return $"{what} copies the program that's running, so it has to be run from the downloaded program, not through dotnet.";
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return $"{what} is for Linux and Windows.";
        if (OperatingSystem.IsLinux() && !Directory.Exists("/run/systemd/system"))
            return $"{what} sets music-id up as a systemd service, and this machine isn't running systemd. Use whatever starts services here instead, with deploy/music-id.service as a guide.";
        if (!Environment.IsPrivilegedProcess)
            return OperatingSystem.IsWindows()
                ? $"{what} changes Windows' services, so it has to be run from an administrator's prompt."
                : $"{what} writes a systemd unit and makes an account, so it has to be run as root: sudo music-id {what}";
        return null;
    }

    /// <summary>The settings to install with: the data folder's file, if there is one, with the switches given put in it.</summary>
    private static Settings SettingsFor(string data, SettingsSwitches switches)
    {
        if (Path.GetPathRoot(data) == data) throw new Failed($"Give the data a folder of its own, not {data}.");
        var settings = Directory.Exists(data) ? Settings.Load(data) : new Settings { DataFolder = data };
        switches.ApplyTo(settings);
        if (settings.Problem() is { } problem) throw new Failed(problem);
        return settings;
    }

    private static async Task<bool> AnswersAsync(Settings settings)
    {
        for (var tries = 0; tries < 60; tries++)
        {
            if (await StatusCommand.TryGetAsync(settings, TimeSpan.FromSeconds(2)) is { Answered: true }) return true;
            await Task.Delay(500);
        }
        return false;
    }

    private static void Done(Settings settings, string manage)
    {
        Console.WriteLine();
        Console.WriteLine($"music-id is installed, and answering on {settings.Endpoint.LocalUrl()}.");
        Console.WriteLine($"Its data and its settings ({Settings.FileName}) are in {settings.DataFolder}.");
        Console.WriteLine("music-id status says how it's doing.");
        if (!settings.Endpoint.IsLoopback)
            Console.WriteLine($"It's listening on {settings.Listen}: if there's a firewall, open port {settings.Endpoint.Port} for the computers that use it. Every request needs the API key.");
        Console.WriteLine(manage);
    }

    private static (int Code, string Output) Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Run(start);
    }

    /// <summary>For Windows' own commands, which read their command line in ways of their own.</summary>
    private static (int Code, string Output) RunLine(string file, string arguments) =>
        Run(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });

    private static (int Code, string Output) Run(ProcessStartInfo start)
    {
        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return (process.ExitCode, (output.Result + errors.Result).Trim());
        }
        catch (Win32Exception exception)
        {
            return (-1, $"{start.FileName} couldn't be run: {exception.Message}");
        }
    }

    private static void Must((int Code, string Output) result, string what)
    {
        if (result.Code != 0) throw new Failed($"{what} failed: {result.Output}");
    }

    /// <summary>Asks before deleting the data folder, and keeps it unless the answer is to delete it. With --yes, nobody
    /// is asked, and it's kept: the data takes hours to build again.</summary>
    private static bool DeleteData(string data, bool yes)
    {
        if (!Directory.Exists(data)) return false;
        Console.WriteLine();
        Console.WriteLine($"The data folder, {data}, is still there, with the settings and the data built from MusicBrainz and AcoustID.");
        if (yes || Console.IsInputRedirected)
        {
            Console.WriteLine($"Kept {data}. Delete it yourself if it isn't wanted any more.");
            return false;
        }
        Console.Write("Type delete to delete it as well, which can't be undone, or press Enter to keep it: ");
        if (Console.ReadLine()?.Trim() != "delete")
        {
            Console.WriteLine($"Kept {data}.");
            return false;
        }
        Directory.Delete(data, recursive: true);
        Console.WriteLine($"Deleted {data}.");
        return true;
    }

    // ---- Linux, under systemd ----

    /// <summary>The unit in deploy/music-id.service, as it is in the repository.</summary>
    public static string UnitTemplate()
    {
        using var stream = typeof(Installer).Assembly.GetManifestResourceStream("music-id.service")!;
        return new StreamReader(stream).ReadToEnd();
    }

    /// <summary>The unit to install: the one in deploy, for this data folder, and for the .NET found here when systemd
    /// wouldn't find it by itself.</summary>
    public static string SystemdUnit(string template, string data, string? dotnetRoot)
    {
        var defaultData = data == Settings.LinuxServiceData;
        var lines = new List<string>
        {
            "# Written by music-id service install, and taken away by music-id service uninstall.",
            "# The settings are in music-id.json in the data folder: change them there, then systemctl restart music-id",
        };
        foreach (var line in template.ReplaceLineEndings("\n").TrimEnd().Split('\n').SkipWhile(line => line != "[Unit]"))
        {
            if (line.StartsWith("ExecStart=", StringComparison.Ordinal))
            {
                lines.Add($"ExecStart={LinuxProgram} serve --data {data}");
                if (dotnetRoot is not null) lines.Add($"Environment=DOTNET_ROOT={dotnetRoot}");
            }
            else if (line.StartsWith("StateDirectory", StringComparison.Ordinal))
            {
                if (defaultData) lines.Add(line);
            }
            else if (line.StartsWith("WorkingDirectory=", StringComparison.Ordinal)) lines.Add($"WorkingDirectory={data}");
            else if (line.StartsWith("ReadWritePaths=", StringComparison.Ordinal))
            {
                lines.Add(line);
                if (!defaultData) lines.Add($"ReadWritePaths={data}");
            }
            else lines.Add(line);
        }
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Why the service couldn't use a path, if it couldn't: systemd hides home folders from it, and a unit file
    /// reads spaces, quotes and percent signs as something else.</summary>
    public static string? LinuxPathProblem(string path)
    {
        foreach (var hidden in new[] { "/home", "/root", "/run/user" })
            if (path == hidden || path.StartsWith(hidden + "/", StringComparison.Ordinal))
                return $"The service can't see {path}: home folders are hidden from it. Use a folder outside {hidden}.";
        if (path.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' or '%' or '$'))
            return $"{path} has spaces, quotes, dollar or percent signs in it, which a systemd unit can't take. Use a path without them.";
        return null;
    }

    /// <summary>The .NET music-id runs on, for the service to find the same one, whether or not it's where systemd looks.</summary>
    private static string? DotnetRoot()
    {
        // .../shared/Microsoft.NETCore.App/10.0.x/
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..")));
        if (!Directory.Exists(Path.Combine(root, "host", "fxr"))) return null;
        // Where the program looks by itself: nothing to say then.
        return root is "/usr/share/dotnet" or "/usr/lib/dotnet" or "/usr/lib64/dotnet" ? null : root;
    }

    [SupportedOSPlatform("linux")]
    private static async Task<int> InstallOnLinuxAsync(SettingsSwitches switches)
    {
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(switches.Data ?? Settings.LinuxServiceData));
        if (LinuxPathProblem(data) is { } dataProblem) throw new Failed(dataProblem);
        var dotnetRoot = DotnetRoot();
        if (dotnetRoot is not null && LinuxPathProblem(dotnetRoot) is not null)
            throw new Failed($".NET is in {dotnetRoot}, where the service can't reach it. Install the ASP.NET Core Runtime 10 (or a later one) for the whole machine first.");
        var settings = SettingsFor(data, switches);
        if (settings.Downloads is { } linuxDownloads && LinuxPathProblem(linuxDownloads) is { } downloadsProblem) throw new Failed(downloadsProblem);

        if (File.Exists(LinuxUnit))
        {
            Console.WriteLine("Stopping the music-id that's installed already...");
            Run("systemctl", "stop", ServiceName);
        }

        if (Run("id", "-u", Account).Code != 0)
        {
            var shell = File.Exists("/usr/sbin/nologin") ? "/usr/sbin/nologin" : "/sbin/nologin";
            Must(Run("useradd", "--system", "--user-group", "--home-dir", data, "--shell", shell, Account), $"Making the account {Account}");
            Console.WriteLine($"Made the account {Account}, which music-id runs as. It can touch nothing but its data and its program.");
        }

        Directory.CreateDirectory(LinuxFolder);
        var running = Environment.ProcessPath!;
        if (running != LinuxProgram)
        {
            File.Copy(running, LinuxProgram + ".new", overwrite: true);
            File.SetUnixFileMode(LinuxProgram + ".new", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(LinuxProgram + ".new", LinuxProgram, overwrite: true);
            Console.WriteLine($"Put the program in {LinuxProgram}.");
        }
        // The service's account has the program's folder, so that it can put a new version in it.
        Must(Run("chown", "-R", $"{Account}:{Account}", LinuxFolder), "Giving the program's folder to its account");
        LinkCommand();

        settings.Save();
        Must(Run("chown", "-R", $"{Account}:{Account}", data), "Giving the data folder to music-id's account");
        File.SetUnixFileMode(data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        File.WriteAllText(LinuxUnit, SystemdUnit(UnitTemplate(), data, dotnetRoot));
        File.SetUnixFileMode(LinuxUnit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Must(Run("systemctl", "daemon-reload"), "systemctl daemon-reload");
        Must(Run("systemctl", "enable", ServiceName), "Setting the service to start with the machine");
        Must(Run("systemctl", "restart", ServiceName), "Starting the service");
        if (!await AnswersAsync(settings))
        {
            Console.Error.WriteLine("It's installed, but it isn't answering. What it said:");
            Console.Error.WriteLine(Run("journalctl", "-u", ServiceName, "-n", "20", "--no-pager").Output);
            return 1;
        }

        Done(settings, "systemctl stop music-id, start and restart manage it, and journalctl -u music-id shows its log.");
        return 0;
    }

    /// <summary>music-id on the PATH, as a link to the installed program. A file of that name that isn't the link is
    /// left as it is.</summary>
    [SupportedOSPlatform("linux")]
    private static void LinkCommand()
    {
        var existing = new FileInfo(LinuxLink);
        if (existing.LinkTarget == LinuxProgram) return;
        if (existing.LinkTarget is not null) existing.Delete();
        else if (existing.Exists)
        {
            Console.WriteLine($"{LinuxLink} is there already and isn't a link to {LinuxProgram}, so it's left as it is.");
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(LinuxLink)!);
        File.CreateSymbolicLink(LinuxLink, LinuxProgram);
    }

    [SupportedOSPlatform("linux")]
    private static int UninstallOnLinux(SettingsSwitches switches, bool yes)
    {
        var installedData = File.Exists(LinuxUnit)
            ? File.ReadAllLines(LinuxUnit).Where(line => line.StartsWith("WorkingDirectory=", StringComparison.Ordinal)).Select(line => line["WorkingDirectory=".Length..]).FirstOrDefault()
            : null;
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(switches.Data ?? installedData ?? Settings.LinuxServiceData));
        if (!File.Exists(LinuxUnit) && !Directory.Exists(LinuxFolder) && !Directory.Exists(data))
        {
            Console.WriteLine("It isn't installed.");
            return 0;
        }

        if (File.Exists(LinuxUnit))
        {
            Run("systemctl", "disable", "--now", ServiceName);
            File.Delete(LinuxUnit);
            Run("systemctl", "daemon-reload");
            Run("systemctl", "reset-failed", ServiceName);
            Console.WriteLine("Stopped music-id, and took away its service.");
        }
        if (new FileInfo(LinuxLink).LinkTarget == LinuxProgram) File.Delete(LinuxLink);
        if (Directory.Exists(LinuxFolder))
        {
            Directory.Delete(LinuxFolder, recursive: true);
            Console.WriteLine($"Deleted {LinuxFolder}.");
        }

        if (DeleteData(data, yes) && Run("id", "-u", Account).Code == 0)
        {
            Must(Run("userdel", Account), $"Deleting the account {Account}");
            Console.WriteLine($"Deleted the account {Account}.");
        }
        else if (Directory.Exists(data)) Console.WriteLine($"The account {Account} is kept too, since it owns the data. Installing again picks both up as they are.");
        return 0;
    }

    // ---- Windows, as a service ----

    /// <summary>The service's command line, as sc.exe is given it inside binPath= "...", which reads \" as a quote inside
    /// the value. The paths have no backslash at the end to get in the way.</summary>
    public static string WindowsCommandLine(string program, string data) =>
        $"\"{program}\" serve --service --data \"{data}\"";

    [SupportedOSPlatform("windows")]
    private static async Task<int> InstallOnWindowsAsync(SettingsSwitches switches)
    {
        var defaultData = Settings.DefaultDataFolder();
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(switches.Data ?? defaultData));
        var settings = SettingsFor(data, switches);

        var existing = WindowsService.State();
        if (existing is not null and not "stopped")
        {
            Console.WriteLine("Stopping the music-id that's installed already...");
            WindowsService.Stop(TimeSpan.FromSeconds(60));
        }

        var running = Environment.ProcessPath!;
        if (!running.Equals(WindowsProgram, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(WindowsFolder);
            File.Copy(running, WindowsProgram, overwrite: true);
            Console.WriteLine($"Put the program in {WindowsProgram}.");
        }
        settings.Save();

        var commandLine = WindowsCommandLine(WindowsProgram, data);
        var verb = existing is null ? "create" : "config";
        Must(RunLine("sc.exe", $"{verb} {ServiceName} binPath= \"{commandLine.Replace("\"", "\\\"")}\" start= delayed-auto DisplayName= \"{WindowsService.DisplayName}\" obj= \"{WindowsAccount}\""), "Setting up the service");
        RunLine("sc.exe", $"description {ServiceName} \"Song identification server: MusicBrainz and AcoustID data, answered from this computer. https://github.com/strongthium/music-id\"");
        // Started again when it fails, and when it stops with a code other than 0, which is how it restarts after an update.
        RunLine("sc.exe", $"failure {ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/60000");
        RunLine("sc.exe", $"failureflag {ServiceName} 1");

        // The service's own account may change its data and its program, and nothing else. The default data folder is
        // also kept from other users, since its settings can hold the API key.
        if (data.Equals(defaultData, StringComparison.OrdinalIgnoreCase))
            Must(RunLine("icacls", $"\"{data}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F \"{WindowsAccount}:(OI)(CI)M\""), "Giving the data folder to music-id's account");
        else Must(RunLine("icacls", $"\"{data}\" /grant \"{WindowsAccount}:(OI)(CI)M\""), "Letting music-id's account change its data folder");
        Must(RunLine("icacls", $"\"{WindowsFolder}\" /grant \"{WindowsAccount}:(OI)(CI)M\""), "Letting music-id's account update its program");
        // A downloads folder elsewhere, such as music-id-fetch's, is one it reads from.
        if (settings.Downloads is { } downloads && Directory.Exists(downloads))
            Must(RunLine("icacls", $"\"{downloads}\" /grant \"{WindowsAccount}:(OI)(CI)RX\""), "Letting music-id's account read its downloads folder");

        if (!System.Diagnostics.EventLog.SourceExists(ServiceName))
            System.Diagnostics.EventLog.CreateEventSource(new EventSourceCreationData(ServiceName, "Application"));

        WindowsService.Start();
        if (!await AnswersAsync(settings))
        {
            Console.Error.WriteLine("It's installed, but it isn't answering. Windows' Event Viewer has what it said, under Windows Logs, Application, source music-id. To see it run, from an administrator's prompt:");
            Console.Error.WriteLine($"  sc.exe stop {ServiceName}");
            Console.Error.WriteLine($"  \"{WindowsProgram}\" serve --data \"{data}\"");
            return 1;
        }

        Done(settings, "sc.exe stop music-id and sc.exe start music-id manage it (or Services, services.msc), and its log is in Event Viewer, under Windows Logs, Application.");
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static int UninstallOnWindows(SettingsSwitches switches, bool yes)
    {
        var state = WindowsService.State();
        string? installedData = null;
        if (state is not null)
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            if (key?.GetValue("ImagePath") is string commandLine && commandLine.IndexOf("--data \"", StringComparison.Ordinal) is var at and >= 0)
            {
                var start = at + "--data \"".Length;
                var end = commandLine.IndexOf('"', start);
                if (end > start) installedData = commandLine[start..end];
            }
        }
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(switches.Data ?? installedData ?? Settings.DefaultDataFolder()));
        if (state is null && !Directory.Exists(WindowsFolder) && !Directory.Exists(data))
        {
            Console.WriteLine("It isn't installed.");
            return 0;
        }

        if (state is not null)
        {
            WindowsService.Stop(TimeSpan.FromSeconds(60));
            Must(RunLine("sc.exe", $"delete {ServiceName}"), "Taking away the service");
            Console.WriteLine("Stopped music-id, and took away its service.");
        }
        if (System.Diagnostics.EventLog.SourceExists(ServiceName)) System.Diagnostics.EventLog.DeleteEventSource(ServiceName);

        if (Directory.Exists(WindowsFolder))
        {
            var parent = Path.GetDirectoryName(WindowsFolder)!;
            if (Path.GetDirectoryName(Environment.ProcessPath)!.Equals(WindowsFolder, StringComparison.OrdinalIgnoreCase))
            {
                // A running program can't be deleted, so a command that outlives it deletes the folder a few seconds after it quits.
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{WindowsFolder}\" & rmdir \"{parent}\" 2>nul") { UseShellExecute = false, CreateNoWindow = true });
                Console.WriteLine($"{WindowsFolder} is deleted a few seconds after this has finished.");
            }
            else
            {
                Directory.Delete(WindowsFolder, recursive: true);
                if (!Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
                Console.WriteLine($"Deleted {WindowsFolder}.");
            }
        }

        DeleteData(data, yes);
        return 0;
    }
}
