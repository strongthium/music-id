using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Strongthium.MusicId.Fetch.App;

/// <summary>A line of the Verified list.</summary>
public sealed record LogLine(string Icon, Brush IconBrush, string Time, string Text, string Count);

/// <summary>A file being downloaded or checked, as shown under Now.</summary>
public sealed record ActiveRow(string Path, string State, double Share, bool Unknown);

/// <summary>
/// Start reads the lists from both servers and then downloads and checks every file that isn't here yet. The page shows
/// the run's state twice a second. Verified files and problems are passed from the download's threads through a queue
/// and added to the list on the same tick, so that a quick run (every file already here, checked again) doesn't flood
/// the window. While it runs, Windows is asked not to sleep.
/// </summary>
public sealed partial class DownloadPage : UserControl
{
    private const int LogLimit = 2000;
    private const string Tick = "", Warning = "";

    private readonly FetchOptions options = Program.LoadOptions();
    private readonly ObservableCollection<LogLine> log = [];
    private readonly ConcurrentQueue<LogLine> arriving = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<string, CheckBox> musicBrainzBoxes = [];
    private readonly Dictionary<string, CheckBox> acoustIdBoxes = [];
    private CancellationTokenSource? stop;
    private Fetcher? fetcher;
    private Task? run;
    private int problems;

    public bool Running => run is { IsCompleted: false };

    public DownloadPage()
    {
        InitializeComponent();
        Log.ItemsSource = log;
        timer.Tick += (_, _) => ShowStatus();
        foreach (var part in DataSets.MusicBrainzParts) musicBrainzBoxes[part.Name] = AddPart(MusicBrainzList, part, options.MusicBrainz.Contains(part.Name));
        foreach (var part in DataSets.AcoustIdParts) acoustIdBoxes[part.Name] = AddPart(AcoustIdList, part, options.AcoustId.Contains(part.Name));
        for (var count = 1; count <= FetchOptions.MaxConnections; count++) ConnectionsBox.Items.Add(count);
        ConnectionsBox.SelectedItem = options.Connections;
        ShowFolder();
        Subline.Text = "Start reads the lists of files from MusicBrainz and AcoustID, then downloads what isn't here yet.";
        Loaded += (_, _) =>
        {
            if (Program.StartNow && run is null) Start();
        };
    }

    private CheckBox AddPart(ItemsControl list, Part part, bool on)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = part.Name + (part.UsedByMusicId ? "" : "  (not used by music-id)") });
        text.Children.Add(new TextBlock { Text = part.Description, Style = (Style)FindResource("Caption") });
        var box = new CheckBox { Content = text, IsChecked = on, Margin = new Thickness(0, 2, 0, 2) };
        box.Click += (_, _) => SaveChoices();
        list.Items.Add(box);
        return box;
    }

    private void SaveChoices()
    {
        options.MusicBrainz = [.. musicBrainzBoxes.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key)];
        options.AcoustId = [.. acoustIdBoxes.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key)];
        if (ConnectionsBox.SelectedItem is int connections) options.Connections = connections;
        Program.SaveOptions(options);
    }

    private void Connections_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) SaveChoices();
    }

    private void ShowFolder()
    {
        FolderBox.Text = options.DataFolder;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(options.DataFolder)!);
            FreeText.Text = drive.IsReady
                ? $"{Sizes.Format(drive.AvailableFreeSpace)} free on {drive.Name.TrimEnd('\\')}. Everything music-id uses comes to about 431 GB (December 2026), and grows by about 2 GB a month."
                : $"{drive.Name.TrimEnd('\\')} isn't ready.";
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            FreeText.Text = "The free space there can't be read.";
        }
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where to download the data", Multiselect = false };
        if (Directory.Exists(options.DataFolder)) dialog.InitialDirectory = options.DataFolder;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        options.DataFolder = dialog.FolderName;
        Program.SaveOptions(options);
        ShowFolder();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(options.DataFolder))
        {
            FreeText.Text = $"{options.DataFolder} isn't there yet: Start makes it.";
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { options.DataFolder } })?.Dispose();
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (Running) Stop();
        else Start();
    }

    /// <summary>Stops the download, keeping what it has, and then does something (closes the window).</summary>
    public void StopThen(Action then)
    {
        Stop();
        run?.ContinueWith(_ => Dispatcher.BeginInvoke(then), TaskScheduler.Default);
    }

    private void Stop()
    {
        if (stop is null || stop.IsCancellationRequested) return;
        stop.Cancel();
        StartButton.IsEnabled = false;
        StartButton.Content = "Stopping…";
        Headline.Text = "Stopping…";
        Subline.Text = "What's half downloaded is kept, and Start continues from there.";
    }

    private void Start()
    {
        SaveChoices();
        options.Recheck = RecheckBox.IsChecked == true;
        if (options.Problem() is { } problem)
        {
            Headline.Text = "Not started";
            Subline.Text = problem;
            return;
        }
        run = RunAsync();
    }

    private async Task RunAsync()
    {
        stop = new CancellationTokenSource();
        SettingsCard.IsEnabled = false;
        StartButton.Content = "Stop";
        StartButton.IsEnabled = true;
        log.Clear();
        problems = 0;
        LogCaption.Text = "Each file checked in this run, the latest first, with any problem on the way.";
        Headline.Text = "Reading the lists of files…";
        Subline.Text = "";
        Bar.IsIndeterminate = true;
        // Taken here, on the window's thread: the lines are made on the download's threads.
        accent = TryFindResource("AccentTextFillColorPrimaryBrush") as Brush ?? accent;
        caution = TryFindResource("SystemFillColorCautionBrush") as Brush ?? caution;
        KeepAwake(true);
        try
        {
            using var http = FetchClient.Create(options.Connections);
            Catalog catalog;
            try
            {
                catalog = await new CatalogReader(http, Endpoints.Public, TimeProvider.System)
                    .ReadAsync(options, new Progress<string>(text => Subline.Text = text), stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                Finish("Stopped", "Nothing was downloaded.");
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                Finish("The lists of files couldn't be read", Explain(exception) + " Start tries again.");
                return;
            }

            fetcher = new Fetcher(http, options, catalog);
            fetcher.Verified += done => arriving.Enqueue(new LogLine(Tick, Accent(), Now(), done.File.Path + "  ·  " + Sizes.Format(done.Size),
                $"{Sizes.Count(done.Verified)} of {Sizes.Count(done.Total)}"));
            fetcher.Note += text =>
            {
                Interlocked.Increment(ref problems);
                arriving.Enqueue(new LogLine(Warning, Caution(), Now(), text, ""));
            };
            Bar.IsIndeterminate = false;
            timer.Start();
            var token = stop.Token;
            var result = await Task.Run(() => fetcher.RunAsync(token));
            timer.Stop();
            ShowStatus();
            ShowResult(result, catalog);
        }
        finally
        {
            KeepAwake(false);
            options.Recheck = false;
            RecheckBox.IsChecked = false;
            SettingsCard.IsEnabled = true;
            StartButton.IsEnabled = true;
            StartButton.Content = "Start";
            Bar.IsIndeterminate = false;
            ShowFolder();
            stop.Dispose();
            stop = null;
        }
    }

    private void ShowResult(FetchResult result, Catalog catalog)
    {
        var verified = Sizes.Count(result.Verified);
        var total = Sizes.Count(result.Total);
        if (result.Problem is { } problem) Finish("Stopped by a problem", problem);
        else if (result.Stopped) Finish($"Stopped: {verified} of {total} files verified", "What was half downloaded is kept, and Start continues from there.");
        else if (result.Failed.Count > 0)
        {
            foreach (var (file, reason) in result.Failed) arriving.Enqueue(new LogLine(Warning, Caution(), Now(), $"Not downloaded: {file.Path}: {reason}", ""));
            DrainLog();
            Finish($"{verified} of {total} files verified; {Sizes.Count(result.Failed.Count)} couldn't be downloaded", "They're listed below. Start tries them again.");
        }
        else
        {
            var through = catalog.AcoustIdThrough is { } day ? $"AcoustID through {day:yyyy-MM-dd}" : null;
            var export = catalog.Export is { } name ? $"MusicBrainz export {name}" : null;
            Finish($"All {total} files are here and verified",
                $"{Sizes.Format(catalog.KnownBytes)} in {options.DataFolder}: {string.Join(", ", new[] { export, through }.Where(text => text is not null))}. Start again later to fetch what's new.");
        }
    }

    private void Finish(string headline, string detail)
    {
        Headline.Text = headline;
        Subline.Text = detail;
    }

    private void ShowStatus()
    {
        DrainLog();
        if (fetcher is null) return;
        var status = fetcher.Status();
        VerifiedText.Text = Sizes.Count(status.Verified);
        LeftText.Text = Sizes.Count(status.Remaining);
        BytesText.Text = $"{Sizes.Format(status.VerifiedBytes + status.InProgressBytes)}";
        BytesCaption.Text = $"of {Sizes.Format(status.TotalBytes)} here";
        Bar.Value = status.TotalBytes > 0 ? 1000.0 * (status.VerifiedBytes + status.InProgressBytes) / status.TotalBytes : 0;
        var downloading = status.Active.Any(file => !file.Checking);
        SpeedText.Text = downloading ? Sizes.Speed(status.BytesPerSecond) : "–";
        TimeLeftText.Text = status.TimeLeft is { } left && downloading ? $"about {Sizes.Duration(left)} left" : "speed";

        if (status.Phase == FetchPhase.Downloading && stop is { IsCancellationRequested: false })
        {
            Headline.Text = $"Downloading: {Sizes.Count(status.Verified)} of {Sizes.Count(status.Total)} files verified";
            Subline.Text = $"{Sizes.Count(status.Remaining)} files left" + (status.Failed > 0 ? $", {Sizes.Count(status.Failed)} given up for now" : "") +
                (fetcher.AlreadyHad > 0 ? $". {Sizes.Count(fetcher.AlreadyHad)} were here already." : ".");
        }

        ActiveList.ItemsSource = status.Active.Select(file =>
        {
            var share = file.Size is > 0 ? Math.Min(1.0, (double)file.Done / file.Size.Value) : 0;
            var verb = file.Checking ? "Checking" : "Downloading";
            var state = file.Size is { } size ? $"{verb}  {share * 100:F0}% of {Sizes.Format(size)}" : $"{verb}  {Sizes.Format(file.Done)}";
            return new ActiveRow(file.Path, state, share * 1000, file.Size is null);
        }).ToList();
        NothingNow.Visibility = status.Active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrainLog()
    {
        var added = false;
        while (arriving.TryDequeue(out var line))
        {
            log.Insert(0, line);
            added = true;
        }
        if (!added) return;
        while (log.Count > LogLimit) log.RemoveAt(log.Count - 1);
        LogCaption.Text = problems > 0
            ? $"Each file checked in this run, the latest first, and {Sizes.Count(problems)} problems on the way (marked)."
            : "Each file checked in this run, the latest first, with any problem on the way.";
    }

    private Brush accent = Brushes.SteelBlue, caution = Brushes.DarkOrange;

    private Brush Accent() => accent;

    private Brush Caution() => caution;

    private static string Now() => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Explain(Exception exception) => exception switch
    {
        OperationCanceledException => "The server took too long to answer.",
        HttpRequestException { StatusCode: null, InnerException: { } inner } => inner.Message,
        _ => exception.Message,
    };

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        e.Handled = true;
    }

    /// <summary>Asks Windows not to sleep while this thread (the window's) says so. The screen may still turn off.</summary>
    private static void KeepAwake(bool on) => SetThreadExecutionState(on ? Continuous | SystemRequired : Continuous);

    private const uint Continuous = 0x80000000, SystemRequired = 0x00000001;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
