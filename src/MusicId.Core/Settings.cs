using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Strongthium.MusicId;

/// <summary>Where music-id listens, and how: <c>127.0.0.1:7845</c>, <c>[::1]:7845</c>, <c>localhost:7845</c> (both
/// loopbacks), or <c>*:7845</c> (every address). <see cref="Address"/> is null for localhost.</summary>
public sealed record ListenAddress(IPAddress? Address, int Port)
{
    public bool IsLocalhost => Address is null;

    /// <summary>Whether only this computer can reach it.</summary>
    public bool IsLoopback => Address is null || IPAddress.IsLoopback(Address);

    /// <summary>The address a client on this computer uses to reach it.</summary>
    public string LocalUrl(int? port = null)
    {
        var host = Address switch
        {
            null => "localhost",
            _ when Address.Equals(IPAddress.Any) => "127.0.0.1",
            _ when Address.Equals(IPAddress.IPv6Any) => "[::1]",
            { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 } => $"[{Address}]",
            _ => Address.ToString(),
        };
        return $"http://{host}:{(port ?? Port).ToString(CultureInfo.InvariantCulture)}";
    }

    public static bool TryParse(string? text, out ListenAddress address)
    {
        address = null!;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > 65535)
            return false;
        var host = text[..colon];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = new ListenAddress(null, port);
            return true;
        }
        if (host == "*")
        {
            address = new ListenAddress(IPAddress.Any, port);
            return true;
        }
        // An IPv6 address goes in brackets, so that its own colons aren't taken for the port's.
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        else if (host.Contains(':')) return false;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        address = new ListenAddress(ip, port);
        return true;
    }

    public override string ToString() => Address switch
    {
        null => $"localhost:{Port}",
        _ when Address.Equals(IPAddress.Any) => $"*:{Port}",
        { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 } => $"[{Address}]:{Port}",
        _ => $"{Address}:{Port}",
    };
}

/// <summary>A setting music-id couldn't take, said in words.</summary>
public sealed class SettingsException(string message) : Exception(message);

/// <summary>
/// music-id's settings: <c>music-id.json</c> in the data folder, under the same names as the switches, which win over
/// the file for the run they're given to. A first start writes the file with what it uses, so there is one to change.
/// </summary>
public sealed class Settings
{
    public const string FileName = "music-id.json";
    public const string DefaultListen = "127.0.0.1:7845";
    public const int DefaultPort = 7845;
    public const int MinimumKeyLength = 16;

    /// <summary>Where the service keeps its data on Linux.</summary>
    public const string LinuxServiceData = "/var/lib/music-id";

    /// <summary>The folder with the settings, the data and the downloads.</summary>
    public string DataFolder { get; set; } = DefaultDataFolder();

    public string Listen { get; set; } = DefaultListen;

    /// <summary>The API key; when there's one, every request has to send it in <c>X-Api-Key</c>.</summary>
    public string? Key { get; set; }

    /// <summary>The days to look for MusicBrainz's new export. MetaBrainz makes one on Wednesdays and Saturdays.
    /// AcoustID is refreshed every day whatever these are.</summary>
    public List<DayOfWeek> RefreshDays { get; set; } = [DayOfWeek.Wednesday, DayOfWeek.Saturday];

    /// <summary>Whether a new version is installed by itself, rather than only reported in the status.</summary>
    public bool AutoUpdate { get; set; }

    /// <summary>Where the downloaded data sets are, laid out as music-id-fetch lays them out (musicbrainz/<export>/,
    /// acoustid/<year>/<month>/): a folder music-id-fetch downloads into can be given here. Null is the data folder's
    /// own downloads folder.</summary>
    public string? Downloads { get; set; }

    /// <summary>Where the AcoustID data comes from in music-id's own form, published with <c>music-id publish</c>: the
    /// address of the folder that holds <c>acoustid/</c>, or that folder on this computer. Null replays AcoustID's own
    /// daily files from the downloads instead. A new data folder takes it from <see cref="DefaultAcoustIdFrom"/>; one
    /// whose file was written before there was a default keeps replaying, as it did.</summary>
    public string? AcoustIdFrom { get; set; } = DefaultAcoustIdFrom;

    /// <summary>Where Strongthium publishes the AcoustID data, readable by anyone.</summary>
    public const string DefaultAcoustIdFrom = "https://strongthium-music-id.s3.bhs.io.cloud.ovh.net/";

    /// <summary>What the file and the switch say for replaying AcoustID's own daily files.</summary>
    public const string NoAcoustIdFrom = "none";

    /// <summary>The downloads folder in use: <see cref="Downloads"/>, or the data folder's own.</summary>
    public string DownloadsFolder => Downloads ?? Path.Combine(DataFolder, "downloads");

    public string FilePath => Path.Combine(DataFolder, FileName);

    /// <summary>The parsed <see cref="Listen"/>; ask <see cref="Problem"/> first.</summary>
    public ListenAddress Endpoint => ListenAddress.TryParse(Listen, out var address)
        ? address : throw new SettingsException(ListenProblem(Listen));

    /// <summary>On Windows %ProgramData%\music-id. On Linux /var/lib/music-id for root, and the user's own data folder
    /// (~/.local/share/music-id) for anyone else. The service is always given its folder.</summary>
    public static string DefaultDataFolder()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "music-id");
        if (Environment.IsPrivilegedProcess) return LinuxServiceData;
        var share = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(share, "music-id");
    }

    /// <summary>What's wrong with these settings, in a sentence, if anything is.</summary>
    public string? Problem()
    {
        if (!ListenAddress.TryParse(Listen, out var address)) return ListenProblem(Listen);
        if (Key is { } key && KeyProblem(key) is { } keyProblem) return keyProblem;
        if (AcoustIdFrom is { } from && AcoustIdFromProblem(from) is { } fromProblem) return fromProblem;
        if (!address.IsLoopback && Key is null)
            return $"music-id answers other computers only with an API key, and {Listen} isn't this computer alone. Set one with --key (16 characters or more), or listen on {DefaultListen}.";
        return null;
    }

    private static string ListenProblem(string listen) =>
        $"--listen takes an address and a port, like {DefaultListen}, [::1]:{DefaultPort}, localhost:{DefaultPort} or *:{DefaultPort}, not \"{listen}\".";

    public static string? AcoustIdFromProblem(string from) =>
        from.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || from.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? Uri.TryCreate(from, UriKind.Absolute, out _) ? null : $"--acoustid-from takes an address like https://example.org/music-id/, not \"{from}\"."
            : Path.IsPathFullyQualified(from) ? null : $"--acoustid-from takes an address, or a folder given in full, not \"{from}\".";

    public static string? KeyProblem(string key)
    {
        if (key.Length < MinimumKeyLength) return $"The API key is too short to be safe: it needs {MinimumKeyLength} characters or more.";
        if (key.Any(c => c is <= ' ' or > '~')) return "The API key has to be letters, digits and punctuation, without spaces, so that it can go in a header.";
        return null;
    }

    /// <summary>Reads the days to refresh on: names (<c>wed</c> or <c>wednesday</c>), <c>daily</c>, or <c>never</c>.</summary>
    public static List<DayOfWeek> ParseDays(IEnumerable<string> names)
    {
        var days = new SortedSet<DayOfWeek>();
        foreach (var raw in names)
        {
            var name = raw.Trim().ToLowerInvariant();
            if (name.Length == 0) continue;
            if (name is "daily" or "every-day") return [.. Enum.GetValues<DayOfWeek>()];
            if (name is "never" or "none") continue;
            var day = Enum.GetValues<DayOfWeek>().Cast<DayOfWeek?>().FirstOrDefault(found =>
            {
                var full = found!.Value.ToString().ToLowerInvariant();
                return name == full || (name.Length >= 3 && full.StartsWith(name, StringComparison.Ordinal));
            });
            days.Add(day ?? throw new SettingsException($"\"{raw.Trim()}\" isn't a day. The refresh days are names like wed or wednesday, daily, or never."));
        }
        return [.. days];
    }

    /// <summary>The days as the file and the help write them.</summary>
    public static string DaysText(IReadOnlyCollection<DayOfWeek> days) => days.Count switch
    {
        0 => "never",
        7 => "daily",
        _ => string.Join(",", days.Select(day => day.ToString()[..3].ToLowerInvariant())),
    };

    // ---- The file ----

    private static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    /// <summary>The file as it's written: the same names as the switches. An empty key is no key.</summary>
    private sealed class FileForm
    {
        public string? Listen { get; set; }
        public string? Key { get; set; }
        public string? Downloads { get; set; }
        public string? AcoustidFrom { get; set; }
        public List<string>? RefreshDays { get; set; }
        public bool? AutoUpdate { get; set; }
    }

    /// <summary>The settings in a data folder: its file's, or what's used without one.</summary>
    public static Settings Load(string dataFolder)
    {
        var settings = new Settings { DataFolder = dataFolder };
        if (!File.Exists(settings.FilePath)) return settings;
        FileForm form;
        try
        {
            form = JsonSerializer.Deserialize<FileForm>(File.ReadAllText(settings.FilePath), FileJson) ?? new FileForm();
        }
        catch (JsonException exception)
        {
            throw new SettingsException($"{settings.FilePath} couldn't be read: {exception.Message}");
        }
        if (form.Listen is not null) settings.Listen = form.Listen;
        if (form.Key is { Length: > 0 }) settings.Key = form.Key;
        if (form.Downloads is { Length: > 0 } downloads) settings.Downloads = Path.GetFullPath(downloads, dataFolder);
        // Before there was a default, an empty or missing acoustid-from replayed the daily files, so it still does.
        settings.AcoustIdFrom = form.AcoustidFrom is { Length: > 0 } from && !from.Equals(NoAcoustIdFrom, StringComparison.OrdinalIgnoreCase)
            ? from : null;
        if (form.RefreshDays is not null) settings.RefreshDays = ParseDays(form.RefreshDays);
        if (form.AutoUpdate is { } autoUpdate) settings.AutoUpdate = autoUpdate;
        return settings;
    }

    /// <summary>Writes the file whole, so that it's never left half written.</summary>
    public void Save()
    {
        Directory.CreateDirectory(DataFolder);
        var form = new FileForm
        {
            Listen = Listen,
            Key = Key ?? "",
            Downloads = Downloads ?? "",
            AcoustidFrom = AcoustIdFrom ?? NoAcoustIdFrom,
            RefreshDays = [.. RefreshDays.Select(day => day.ToString().ToLowerInvariant())],
            AutoUpdate = AutoUpdate,
        };
        var temporary = FilePath + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(form, FileJson) + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            // Written by root into a service's folder, the file goes to the folder's owner, the service's account, which
            // otherwise couldn't read it.
            if (Environment.IsPrivilegedProcess) KeepOwner(temporary);
        }
        File.Move(temporary, FilePath, overwrite: true);
    }

    private void KeepOwner(string file)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("chown") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { $"--reference={DataFolder}", file }) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start);
            process?.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Without chown the file stays root's, as it would have been anyway.
        }
    }
}

/// <summary>Settings given as switches, which win over the file. Null is a switch that wasn't given.</summary>
public sealed class SettingsSwitches
{
    public string? Data { get; set; }
    public string? Downloads { get; set; }
    public string? AcoustIdFrom { get; set; }
    public string? Listen { get; set; }
    public string? Key { get; set; }
    public List<DayOfWeek>? RefreshDays { get; set; }
    public bool? AutoUpdate { get; set; }

    /// <summary>Whether a setting the file keeps was given, rather than only the folder.</summary>
    public bool ChangesFile => Downloads is not null || AcoustIdFrom is not null || Listen is not null || Key is not null || RefreshDays is not null || AutoUpdate is not null;

    public void ApplyTo(Settings settings)
    {
        if (Downloads is not null) settings.Downloads = Downloads.Length == 0 || Downloads.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : Path.GetFullPath(Downloads);
        if (AcoustIdFrom is not null)
            settings.AcoustIdFrom = AcoustIdFrom.Length == 0 || AcoustIdFrom.Equals(Settings.NoAcoustIdFrom, StringComparison.OrdinalIgnoreCase) ? null
                : AcoustIdFrom.Equals("default", StringComparison.OrdinalIgnoreCase) ? Settings.DefaultAcoustIdFrom
                : AcoustIdFrom.Contains("://", StringComparison.Ordinal) ? AcoustIdFrom : Path.GetFullPath(AcoustIdFrom);
        if (Listen is not null) settings.Listen = Listen;
        if (Key is not null) settings.Key = Key.Length == 0 || Key.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : Key;
        if (RefreshDays is not null) settings.RefreshDays = RefreshDays;
        if (AutoUpdate is { } autoUpdate) settings.AutoUpdate = autoUpdate;
    }

    /// <summary>Takes one of the settings' switches from the command line, if <paramref name="args"/>[i] is one, moving
    /// <paramref name="i"/> past its value.</summary>
    public bool TryTake(string[] args, ref int i)
    {
        var at = i;
        string Next() => at + 1 < args.Length ? args[++at] : throw new ArgumentException($"{args[at]} needs a value.");
        switch (args[i])
        {
            case "--data": Data = Path.GetFullPath(Next()); break;
            case "--downloads": Downloads = Next(); break;
            case "--acoustid-from": AcoustIdFrom = Next(); break;
            case "--listen": Listen = Next(); break;
            case "--key": Key = Next(); break;
            case "--refresh-days":
                try
                {
                    RefreshDays = Settings.ParseDays(Next().Split(','));
                }
                catch (SettingsException exception)
                {
                    throw new ArgumentException(exception.Message);
                }
                break;
            case "--auto-update":
                AutoUpdate = true;
                if (at + 1 < args.Length && args[at + 1].ToLowerInvariant() is "on" or "off" or "yes" or "no" or "true" or "false")
                    AutoUpdate = args[++at].ToLowerInvariant() is "on" or "yes" or "true";
                break;
            default: return false;
        }
        i = at;
        return true;
    }
}
