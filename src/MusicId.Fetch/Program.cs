using System.Text.Json;
using System.Windows;

namespace Strongthium.MusicId.Fetch.App;

/// <summary>
/// The command line: <c>--start</c> starts downloading straight away; <c>--theme light|dark</c> sets the look rather
/// than following Windows; <c>--view about</c> opens on the About page; <c>--shot file.png</c> saves a picture of the
/// window and quits (for the manual's pictures); <c>--wait-for pid</c> is how an update starts
/// the new program.
/// </summary>
internal static class Program
{
    public static bool StartNow { get; private set; }
    public static string? StartView { get; private set; }
    public static string? ShotFile { get; private set; }

    /// <summary>The window's settings: the data folder and what to download.</summary>
    public static string SettingsFile { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strongthium", "music-id-fetch", "settings.json");

    [STAThread]
    private static int Main(string[] args)
    {
        string? theme = null;
        int? waitFor = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--start": StartNow = true; break;
                case "--theme" when i + 1 < args.Length: theme = args[++i]; break;
                case "--view" when i + 1 < args.Length: StartView = args[++i]; break;
                case "--shot" when i + 1 < args.Length: ShotFile = Path.GetFullPath(args[++i]); break;
                case "--wait-for" when i + 1 < args.Length && int.TryParse(args[i + 1], out var pid):
                    waitFor = pid;
                    i++;
                    break;
            }
        }

        // Updated: the copy that started this one is quitting, and its file can go once it has.
        Updater.Tidy(waitFor);

        var app = new App();
        app.InitializeComponent();
        app.ThemeMode = theme switch
        {
            "light" => ThemeMode.Light,
            "dark" => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        return app.Run();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The saved settings, or the defaults when there are none or they can't be read.</summary>
    public static FetchOptions LoadOptions()
    {
        try
        {
            if (File.Exists(SettingsFile) && JsonSerializer.Deserialize<FetchOptions>(File.ReadAllText(SettingsFile), Json) is { } saved)
            {
                saved.MusicBrainz = [.. saved.MusicBrainz.Where(name => DataSets.MusicBrainzParts.Any(part => part.Name == name)).Distinct()];
                saved.AcoustId = [.. saved.AcoustId.Where(name => DataSets.AcoustIdParts.Any(part => part.Name == name)).Distinct()];
                saved.Connections = Math.Clamp(saved.Connections, 1, FetchOptions.MaxConnections);
                return saved;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new FetchOptions();
    }

    public static void SaveOptions(FetchOptions options)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(options, Json));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not saved: the same choices are asked for next time.
        }
    }
}
