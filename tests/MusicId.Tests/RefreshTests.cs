using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Strongthium.MusicId.Fetch;

namespace Strongthium.MusicId.Tests;

/// <summary>Refreshing: when MusicBrainz is asked, downloading and building a newer export, failures that leave the data
/// as it was, and the update check.</summary>
public sealed class RefreshTests : IDisposable
{
    private static readonly Endpoints Made = new(FakeServer.MusicBrainz, FakeServer.AcoustId, new DateOnly(2026, 11, 29));
    private static readonly DayOfWeek[] WednesdayAndSaturday = [DayOfWeek.Wednesday, DayOfWeek.Saturday];
    private readonly WorkFolder folder = new();

    public void Dispose() => folder.Dispose();

    private static DateTimeOffset At(int day, int hour = 12) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Exports_are_dated_by_their_names()
    {
        Assert.Equal(new DateOnly(2026, 12, 5), RefreshSchedule.ExportDate("20261205-002220"));
        Assert.Null(RefreshSchedule.ExportDate("latest"));
        Assert.Null(RefreshSchedule.ExportDate(null));
        Assert.Equal(new DateOnly(2026, 12, 5), RefreshSchedule.LatestRefreshDay(new DateOnly(2026, 12, 7), WednesdayAndSaturday));   // a Monday
        Assert.Equal(new DateOnly(2026, 12, 9), RefreshSchedule.LatestRefreshDay(new DateOnly(2026, 12, 9), WednesdayAndSaturday));   // the Wednesday itself
        Assert.Null(RefreshSchedule.LatestRefreshDay(new DateOnly(2026, 12, 9), []));
    }

    [Fact]
    public void MusicBrainz_is_asked_once_a_refresh_day_has_come_and_not_again_for_hours_when_nothing_is_newer()
    {
        Assert.True(RefreshSchedule.MusicBrainzDue(At(7), WednesdayAndSaturday, null, null));                       // nothing here
        Assert.False(RefreshSchedule.MusicBrainzDue(At(7), WednesdayAndSaturday, "20261205-002220", null));        // Saturday's, on Monday
        Assert.True(RefreshSchedule.MusicBrainzDue(At(9, 1), WednesdayAndSaturday, "20261205-002220", null));      // Wednesday has come
        Assert.True(RefreshSchedule.MusicBrainzDue(At(10), WednesdayAndSaturday, "20261205-002220", null));        // and gone, while it was off
        Assert.False(RefreshSchedule.MusicBrainzDue(At(9, 13), WednesdayAndSaturday, "20261205-002220", At(9, 11))); // asked 2 hours ago
        Assert.True(RefreshSchedule.MusicBrainzDue(At(9, 15), WednesdayAndSaturday, "20261205-002220", At(9, 11)));  // 4 hours ago
        Assert.False(RefreshSchedule.MusicBrainzDue(At(9), [], "20261205-002220", null));                          // no refresh days
        Assert.True(RefreshSchedule.MusicBrainzDue(At(9), [], null, null));                                         // but none here yet
    }

    /// <summary>A made-up MusicBrainz serving the made-up export (the real bzip2 files of Data/) as this name.</summary>
    private static FakeServer Server(string export)
    {
        var server = new FakeServer();
        server.Export(export, new Dictionary<string, byte[]>
        {
            ["mbdump"] = File.ReadAllBytes(Path.Combine(FakeDump.Data, "dump-core.tar.bz2")),
            ["mbdump-derived"] = File.ReadAllBytes(Path.Combine(FakeDump.Data, "dump-derived.tar.bz2")),
            ["mbdump-cover-art-archive"] = File.ReadAllBytes(Path.Combine(FakeDump.Data, "dump-covers.tar.bz2")),
        });
        return server;
    }

    private DataManager Manager(Settings settings, ServerState state, FakeServer server, DateTimeOffset now) =>
        new(settings, state, NullLogger.Instance, endpoints: Made, clock: new FixedClock(now), client: server.Client) { FetchWait = _ => TimeSpan.Zero };

    private static string Latest => new Uri(FakeServer.MusicBrainz, "LATEST").AbsoluteUri;

    [Fact]
    public async Task A_new_export_is_downloaded_into_its_own_folder_and_built()
    {
        var settings = new Settings { DataFolder = Path.Combine(folder.Path, "data"), AcoustIdFrom = null };
        var server = Server("20261209-002010");
        var state = new ServerState();
        using (var data = Manager(settings, state, server, At(9)))
        {
            data.Load();
            Assert.True(data.Downloads);
            Assert.True(await data.RefreshAsync(force: false, TestContext.Current.CancellationToken));
            Assert.Equal("20261209-002010", state.MusicBrainz!.Manifest.Export);
            Assert.True(File.Exists(Path.Combine(settings.DownloadsFolder, "musicbrainz", "20261209-002010", "mbdump.tar.bz2")));
            Assert.True(state.Data.LastRefresh!.Ok);
            Assert.Null(state.Data.Build is { Stage: "downloading" } ? state.Data.Build : null);

            // The same day again: not due, so MusicBrainz isn't asked.
            var asked = server.Gets(Latest);
            Assert.False(await data.RefreshAsync(force: false, TestContext.Current.CancellationToken));
            Assert.Equal(asked, server.Gets(Latest));
        }

        // Saturday, with nothing newer yet: asked once, then left alone for a few hours, unless asked to refresh.
        var later = new ServerState();
        using var again = Manager(settings, later, server, At(12));
        again.Load();
        var before = server.Gets(Latest);
        Assert.False(await again.RefreshAsync(force: false, TestContext.Current.CancellationToken));
        Assert.Equal(before + 1, server.Gets(Latest));
        Assert.False(await again.RefreshAsync(force: false, TestContext.Current.CancellationToken));
        Assert.Equal(before + 1, server.Gets(Latest));
        Assert.False(await again.RefreshAsync(force: true, TestContext.Current.CancellationToken));
        Assert.Equal(before + 2, server.Gets(Latest));
        Assert.Equal("20261209-002010", later.MusicBrainz!.Manifest.Export);
    }

    [Fact]
    public async Task A_failed_download_leaves_the_data_as_it_was_and_says_why()
    {
        var settings = new Settings { DataFolder = Path.Combine(folder.Path, "data"), AcoustIdFrom = null };
        var server = Server("20261209-002010");
        var state = new ServerState();
        using var data = Manager(settings, state, server, At(9));
        data.Load();
        Assert.True(await data.RefreshAsync(force: false, TestContext.Current.CancellationToken));

        // A newer export whose file doesn't match its checksum, every time.
        server.Export("20261212-001500", new Dictionary<string, byte[]> { ["mbdump"] = FakeServer.Noise(5_000, 9) }, wrongSumFor: "mbdump");
        Assert.False(await data.RefreshAsync(force: true, TestContext.Current.CancellationToken));
        Assert.Equal("20261209-002010", state.MusicBrainz!.Manifest.Export);
        Assert.False(state.Data.LastRefresh!.Ok);
        Assert.Contains("20261212-001500", state.Data.LastRefresh.Message);

        // MusicBrainz not answering at all.
        server.Files.Clear();
        Assert.False(await data.RefreshAsync(force: true, TestContext.Current.CancellationToken));
        Assert.Contains("latest export", state.Data.LastRefresh!.Message);
        Assert.Equal("20261209-002010", state.MusicBrainz!.Manifest.Export);
    }

    [Fact]
    public async Task A_downloads_folder_given_with_downloads_is_only_read()
    {
        var settings = new Settings { DataFolder = Path.Combine(folder.Path, "data"), Downloads = Path.Combine(folder.Path, "fetched"), AcoustIdFrom = null };
        var server = Server("20261209-002010");
        using var data = Manager(settings, new ServerState(), server, At(9));
        data.Load();
        Assert.False(data.Downloads);
        Assert.False(await data.RefreshAsync(force: true, TestContext.Current.CancellationToken));
        Assert.Empty(server.Requests);
        Assert.False(Directory.Exists(settings.DownloadsFolder));
    }

    [Fact]
    public async Task Asking_for_a_refresh_wakes_the_loop()
    {
        var settings = new Settings { DataFolder = Path.Combine(folder.Path, "data"), AcoustIdFrom = null };
        var server = Server("20261209-002010");
        var state = new ServerState();
        using var data = Manager(settings, state, server, At(9));
        data.Load();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = data.RunAsync(stop.Token);
        for (var i = 0; i < 300 && state.MusicBrainz is null; i++) await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.NotNull(state.RefreshNow);
        var asked = server.Gets(Latest);

        state.RefreshNow!();   // not due by the schedule, so only the request makes it ask
        for (var i = 0; i < 300 && server.Gets(Latest) == asked; i++) await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(asked + 1, server.Gets(Latest));
        stop.Cancel();
        await running;
    }

    private sealed class Lines : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Said { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Said.Add(formatter(state, exception));
    }

    private static Release Newer => new(new Version(99, 0, 0, 0), "https://github.com/strongthium/music-id/releases/tag/v99.0.0.0", new Dictionary<string, string>());

    [Theory]
    [InlineData(false, false, false, false)]   // reported only
    [InlineData(true, false, true, false)]     // installed, used from the next start
    [InlineData(true, true, true, true)]       // installed, and stops for the service manager to start it
    public async Task A_newer_version_is_reported_and_installed_when_asked_to(bool autoUpdate, bool service, bool installs, bool restarts)
    {
        var state = new ServerState();
        var log = new Lines();
        var installed = 0;
        var checker = new UpdateChecker(new Settings { AutoUpdate = autoUpdate }, state, log,
            _ => Task.FromResult(Newer), (_, _) => { installed++; return Task.CompletedTask; }, service);
        Assert.Equal(restarts, await checker.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(new Version(99, 0, 0, 0), state.UpdateAvailable);
        Assert.Equal(installs ? 1 : 0, installed);
        Assert.Contains(log.Said, line => line.Contains("99.0.0.0 is available"));

        // A second check doesn't install the same version again.
        await checker.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(installs ? 1 : 0, installed);
    }

    [Fact]
    public async Task No_newer_version_or_no_answer_changes_nothing()
    {
        var state = new ServerState { UpdateAvailable = new Version(98, 0, 0, 0) };
        var same = new UpdateChecker(new Settings { AutoUpdate = true }, state, new Lines(),
            _ => Task.FromResult(new Release(Updater.RunningVersion, "", new Dictionary<string, string>())), (_, _) => throw new InvalidOperationException("not to be installed"), true);
        Assert.False(await same.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Null(state.UpdateAvailable);

        var log = new Lines();
        var offline = new UpdateChecker(new Settings { AutoUpdate = true }, state, log,
            _ => throw new HttpRequestException("no network (made up)"), (_, _) => Task.CompletedTask, true);
        Assert.False(await offline.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Contains(log.Said, line => line.Contains("no network"));

        var failing = new UpdateChecker(new Settings { AutoUpdate = true }, state, log,
            _ => Task.FromResult(Newer), (_, _) => throw new UnauthorizedAccessException("made up"), true);
        Assert.False(await failing.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Contains(log.Said, line => line.Contains("Couldn't install"));
    }
}
