using Microsoft.Extensions.Logging;
using Strongthium.MusicId.AcoustId;
using Strongthium.MusicId.Fetch;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId;

/// <summary>
/// Keeps the server's data: opens the MusicBrainz build and the AcoustID index in use when it starts, then refreshes
/// them, every <see cref="LookEvery"/> and when asked (<see cref="RequestRefresh"/>):
/// <list type="number">
/// <item>MusicBrainz: on the refresh days (<see cref="RefreshSchedule"/>), a newer export is downloaded into the
/// downloads folder, when that's the data folder's own. A folder given with --downloads is music-id-fetch's to keep up to
/// date: it's only read.</item>
/// <item>A newer export in the downloads folder is built.</item>
/// <item>The AcoustID data is brought up to date from its source (<see cref="IAcoustIdSource"/>).</item>
/// </list>
/// Each is built beside the one in use and switched to once it's finished; a failure leaves the data in use as it was,
/// and says why in the status's last refresh.
/// </summary>
internal sealed class DataManager(Settings settings, ServerState state, ILogger logger, IAcoustIdSource? acoustIdSource = null,
    Endpoints? endpoints = null, TimeProvider? clock = null, Func<HttpClient>? client = null) : IDisposable
{
    /// <summary>How often the data is looked at for something newer.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(30);

    private readonly IAcoustIdSource acoustIdFrom = acoustIdSource ?? (settings.AcoustIdFrom is null ? new ReplayedDownloads(settings)
        : new PublishedAcoustId(settings, client ?? (() => FetchClient.Create(connections: 2, program: "music-id")), endpoints ?? Endpoints.Public, clock ?? TimeProvider.System));
    private readonly Endpoints sources = endpoints ?? Endpoints.Public;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim wake = new(0, 1);
    private volatile bool asked;
    private DateTimeOffset? nothingNewAt;
    private RefreshOutcome? lastRefresh;
    private volatile Tuple<string, double>? acoustIdBuildBox;
    private volatile Tuple<string, double?>? downloadingBox;

    private (string Message, double Percent)? acoustIdBuild
    {
        get => acoustIdBuildBox is { } box ? (box.Item1, box.Item2) : null;
        set => acoustIdBuildBox = value is { } v ? Tuple.Create(v.Message, v.Percent) : null;
    }

    /// <summary>How long the downloader waits before trying a file again; tests make it short.</summary>
    internal Func<int, TimeSpan>? FetchWait { get; init; }

    /// <summary>Whether this copy downloads MusicBrainz exports itself: only into the data folder's own downloads.</summary>
    public bool Downloads => settings.Downloads is null;

    /// <summary>Asks for a refresh now, whatever the day: MusicBrainz is asked for its latest export, and whatever is
    /// newer is built.</summary>
    public void RequestRefresh()
    {
        asked = true;
        try
        {
            wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already asked.
        }
    }

    /// <summary>Opens the build in use, if there is one, and tidies away builds that aren't.</summary>
    public void Load()
    {
        var current = MusicBrainzFolder.Current(settings.DataFolder);
        if (current is not null)
        {
            try
            {
                Swap(new MusicBrainzStore(current));
                logger.LogInformation("MusicBrainz data: export {Export}, {Recordings:N0} recordings and {Releases:N0} releases, {Size:0.0} GB, built {Built:yyyy-MM-dd HH:mm}",
                    state.MusicBrainz!.Manifest.Export, state.MusicBrainz.RecordingCount, state.MusicBrainz.ReleaseCount, state.MusicBrainz.Bytes / 1e9, state.MusicBrainz.Manifest.Built.ToLocalTime());
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                logger.LogWarning("The MusicBrainz data in {Folder} can't be used, so it's built again: {Message}", current, exception.Message);
                current = null;
            }
        }
        MusicBrainzFolder.RemoveOld(settings.DataFolder, current);

        var index = OpenAcoustId();
        AcoustIdFolder.RemoveOld(settings.DataFolder, index);
        Report(building: null);
    }

    /// <summary>Opens the AcoustID data in use: the index and its patch, or the index alone when the patch can't be
    /// opened (the next refresh makes it again). Returns the folder opened, or null.</summary>
    private string? OpenAcoustId()
    {
        for (var tries = 0; tries < 2; tries++)
        {
            var index = AcoustIdFolder.Current(settings.DataFolder);
            if (index is null) return null;
            try
            {
                SwapAcoustId(new AcoustIdStore(index, AcoustIdFolder.ArchiveFolder(settings.DataFolder)));
                logger.LogInformation("AcoustID data: through {Through:yyyy-MM-dd}, {Docs:N0} fingerprints of {Tracks:N0} AcoustIDs, built {Built:yyyy-MM-dd HH:mm}",
                    state.AcoustId!.Manifest.Through, state.AcoustId.Manifest.Docs, state.AcoustId.Manifest.Tracks, state.AcoustId.Manifest.Built.ToLocalTime());
                return index;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                if (File.Exists(Path.Combine(index, AcoustIdPatchManifest.FileName)))
                {
                    logger.LogWarning("The AcoustID patch in {Folder} can't be used, so the index is opened without it and patched again: {Message}", index, exception.Message);
                    AcoustIdFolder.DropPatch(settings.DataFolder);
                    continue;
                }
                logger.LogWarning("The AcoustID index in {Folder} can't be used, so it's built again: {Message}", index, exception.Message);
                return null;
            }
        }
        return null;
    }

    /// <summary>Refreshes now, then every <see cref="LookEvery"/> or when asked, until stopped.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        state.RefreshNow = RequestRefresh;
        while (!stop.IsCancellationRequested)
        {
            var force = asked;
            asked = false;
            await RefreshAsync(force, stop);
            try
            {
                await wake.WaitAsync(LookEvery, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One refresh: downloads a newer MusicBrainz export when it's due (or <paramref name="force"/>d), then
    /// builds whatever is newer. Returns whether anything new was built.</summary>
    public async Task<bool> RefreshAsync(bool force, CancellationToken stop)
    {
        if (Downloads) await DownloadMusicBrainzAsync(force, stop);
        if (stop.IsCancellationRequested) return false;
        return await Task.Run(() => BuildIfNewer(stop), CancellationToken.None);
    }

    /// <summary>Asks MusicBrainz for its latest export when one is due, and downloads it when it's newer than any here.
    /// Returns whether one was downloaded.</summary>
    public async Task<bool> DownloadMusicBrainzAsync(bool force, CancellationToken stop)
    {
        var here = new[] { state.MusicBrainz?.Manifest.Export, MusicBrainzFolder.Newest(settings.DownloadsFolder)?.Name }
            .Where(name => name is not null).Max(StringComparer.Ordinal);
        var now = time.GetUtcNow();
        if (!force && !RefreshSchedule.MusicBrainzDue(now, settings.RefreshDays, here, nothingNewAt)) return false;

        using var http = client?.Invoke() ?? FetchClient.Create(connections: 2, program: "music-id");
        var reader = new CatalogReader(http, sources, time);
        string? export = null;
        try
        {
            export = await reader.LatestExportAsync(stop);
            if (here is not null && string.CompareOrdinal(export, here) <= 0)
            {
                nothingNewAt = now;
                if (force) logger.LogInformation("MusicBrainz's latest export is {Export}, which is here already.", export);
                return false;
            }

            logger.LogInformation("Downloading MusicBrainz export {Export} into {Downloads}...", export, settings.DownloadsFolder);
            var options = new FetchOptions { DataFolder = Path.GetFullPath(settings.DownloadsFolder), AcoustId = [], Connections = 2 };
            var catalog = await reader.ReadAsync(options, null, stop);
            var fetcher = FetchWait is { } wait ? new Fetcher(http, options, catalog) { WaitBeforeTry = wait } : new Fetcher(http, options, catalog);
            downloadingBox = Tuple.Create(export, (double?)0);
            Report(building: null);
            using var watching = new Timer(_ =>
            {
                var status = fetcher.Status();
                downloadingBox = Tuple.Create(export, status.TotalBytes > 0 ? (double?)Math.Floor(1000.0 * (status.VerifiedBytes + status.InProgressBytes) / status.TotalBytes) / 10 : null);
                Report(building: null);
            }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
            var result = await fetcher.RunAsync(stop);
            if (result.Failed.Count > 0)
            {
                var (file, reason) = result.Failed[0];
                throw new FetchException($"{result.Failed.Count} of its files couldn't be downloaded, such as {file.Name}: {reason}");
            }
            nothingNewAt = null;
            logger.LogInformation("Downloaded MusicBrainz export {Export}.", export);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            logger.LogInformation("Stopped downloading; it continues where it stopped next time.");
            return false;
        }
        catch (Exception exception) when (exception is HttpRequestException or FetchException or IOException or UnauthorizedAccessException or InvalidDataException or TaskCanceledException)
        {
            nothingNewAt = now;
            var what = export is null ? "Asking MusicBrainz for its latest export" : $"Downloading MusicBrainz export {export}";
            lastRefresh = new RefreshOutcome(time.GetUtcNow(), false, $"{what} failed: {exception.Message}");
            logger.LogError("{What} failed, and the data in use is as it was; it's tried again in {Hours} hours: {Message}",
                what, RefreshSchedule.QuietAfterNothingNew.TotalHours, exception.Message);
            return false;
        }
        finally
        {
            downloadingBox = null;
            Report(building: null);
        }
    }

    /// <summary>Builds the newest downloaded export, if it's newer than the build in use, and brings the AcoustID data
    /// up to date. Returns whether there was anything to build and it was built.</summary>
    public bool BuildIfNewer(CancellationToken stop)
    {
        var musicBrainz = BuildMusicBrainz(stop);
        if (stop.IsCancellationRequested) return musicBrainz;
        var acoustIdBuilt = BuildAcoustId(stop);
        if (!stop.IsCancellationRequested && state.AcoustId is not null && AcoustIdFolder.ShouldRollIn(settings.DataFolder)) RollInAcoustId(stop);
        return musicBrainz || acoustIdBuilt;
    }

    /// <summary>Rolls the AcoustID patch in use into a new index, beside what's in use, which goes on answering.</summary>
    private void RollInAcoustId(CancellationToken stop)
    {
        var patch = state.AcoustId?.PatchManifest;
        logger.LogInformation("Rolling the AcoustID patch ({Changes:N0} fingerprints added, dropped or moved since {Since:yyyy-MM-dd}) into a new index...",
            patch?.Changes ?? 0, patch?.BaseThrough);
        var started = DateTimeOffset.UtcNow;
        var percent = -1.0;
        acoustIdBuild = ("Rolling the patch into the fingerprint index.", 0);
        Report(building: null);
        try
        {
            var folder = AcoustIdFolder.RollIn(settings.DataFolder, (fraction, message) =>
            {
                var rounded = Math.Floor(fraction * 1000) / 10;
                if (rounded <= percent) return;
                percent = rounded;
                acoustIdBuild = (message, rounded);
                Report(building: null);
            }, stop);
            if (folder is null) return;
            var store = new AcoustIdStore(folder, AcoustIdFolder.ArchiveFolder(settings.DataFolder));
            var old = state.AcoustId;
            SwapAcoustId(store);
            logger.LogInformation("Rolled the AcoustID patch into a new index in {Took}: {Docs:N0} fingerprints of {Tracks:N0} AcoustIDs, through {Through:yyyy-MM-dd}",
                Took(DateTimeOffset.UtcNow - started), store.Manifest.Docs, store.Manifest.Tracks, store.Manifest.Through);
            if (old is not null) _ = RemoveIndexWhenClosedAsync(old);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            logger.LogInformation("Stopped rolling in the AcoustID patch; the index and patch in use are as they were.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or OutOfMemoryException or System.Text.Json.JsonException)
        {
            logger.LogError("Rolling in the AcoustID patch failed, and the index and patch in use are as they were: {Message}", exception.Message);
        }
        finally
        {
            acoustIdBuild = null;
            Report(building: null);
        }
    }

    private bool BuildMusicBrainz(CancellationToken stop)
    {
        var export = MusicBrainzFolder.Newest(settings.DownloadsFolder);
        if (export is null)
        {
            if (state.MusicBrainz is null) logger.LogInformation("There's no MusicBrainz export in {Downloads} yet to build from.", settings.DownloadsFolder);
            Report(building: null);
            return false;
        }
        if (!MusicBrainzFolder.IsNewer(export, state.MusicBrainz?.Manifest)) return false;

        logger.LogInformation("Building the MusicBrainz data from export {Export}{Genres}{Covers}...", export.Name,
            export.Derived is null ? ", without genres (mbdump-derived isn't downloaded)" : "",
            export.Covers is null ? ", without front covers (mbdump-cover-art-archive isn't downloaded)" : "");
        var started = DateTimeOffset.UtcNow;
        var percent = 0.0;
        Report(building: (export.Name, 0));
        var progress = new SyncProgress(p =>
        {
            var rounded = Math.Floor(p * 1000) / 10;
            if (rounded <= percent) return;
            percent = rounded;
            Report(building: (export.Name, rounded));
        });
        try
        {
            var folder = MusicBrainzFolder.Build(settings.DataFolder, export, progress, stop);
            var store = new MusicBrainzStore(folder);
            var old = state.MusicBrainz;
            Swap(store);
            lastRefresh = new RefreshOutcome(DateTimeOffset.UtcNow, true, $"Built MusicBrainz export {export.Name} in {(DateTimeOffset.UtcNow - started).TotalMinutes:0.0} minutes.");
            logger.LogInformation("Built the MusicBrainz data from export {Export} in {Minutes:0.0} minutes: {Recordings:N0} recordings, {Releases:N0} releases, {Size:0.0} GB",
                export.Name, (DateTimeOffset.UtcNow - started).TotalMinutes, store.RecordingCount, store.ReleaseCount, store.Bytes / 1e9);
            if (old is not null) _ = RemoveWhenClosedAsync(old.Folder, old);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            logger.LogInformation("Stopped building the MusicBrainz data; the build in use is as it was.");
            return false;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or OutOfMemoryException)
        {
            lastRefresh = new RefreshOutcome(DateTimeOffset.UtcNow, false, $"Building MusicBrainz export {export.Name} failed: {exception.Message}");
            logger.LogError("Building the MusicBrainz data from export {Export} failed, and the data in use is as it was: {Message}", export.Name, exception.Message);
            return false;
        }
        finally
        {
            Report(building: null);
        }
    }

    private bool BuildAcoustId(CancellationToken stop)
    {
        if (!acoustIdFrom.HasWork())
        {
            if (state.AcoustId is null) logger.LogInformation("There's nothing yet to build the AcoustID data from: {Where}.", acoustIdFrom.Where);
            return false;
        }

        logger.LogInformation("Bringing the AcoustID data up to date from {Where}...", acoustIdFrom.Where);
        var started = DateTimeOffset.UtcNow;
        var percent = -1.0;
        acoustIdBuild = ("Replaying AcoustID's days.", 0);
        Report(building: null);
        try
        {
            var folder = acoustIdFrom.Update((fraction, message) =>
            {
                var rounded = Math.Floor(fraction * 1000) / 10;
                if (rounded <= percent) return;
                percent = rounded;
                acoustIdBuild = (message, rounded);
                Report(building: null);
            }, stop);
            if (folder is null || folder == state.AcoustId?.Folder) return false;
            var store = new AcoustIdStore(folder, AcoustIdFolder.ArchiveFolder(settings.DataFolder));
            var old = state.AcoustId;
            SwapAcoustId(store);
            var took = Took(DateTimeOffset.UtcNow - started);
            var how = store.PatchManifest is null ? "built the index" : "patched the index";
            lastRefresh = new RefreshOutcome(DateTimeOffset.UtcNow, true, $"Replayed AcoustID through {store.Manifest.Through:yyyy-MM-dd} and {how} in {took}.");
            logger.LogInformation("Replayed AcoustID through {Through:yyyy-MM-dd} and {How} in {Took}: {Docs:N0} fingerprints of {Tracks:N0} AcoustIDs indexed, of {All:N0} kept",
                store.Manifest.Through, how, took, store.Manifest.Docs, store.Manifest.Tracks, store.Manifest.Fingerprints);
            if (old is not null) _ = RemoveIndexWhenClosedAsync(old);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            logger.LogInformation("Stopped replaying AcoustID; it continues from the last day saved, and the index in use is as it was.");
            return false;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or OutOfMemoryException or System.Text.Json.JsonException)
        {
            lastRefresh = new RefreshOutcome(DateTimeOffset.UtcNow, false, $"Replaying AcoustID failed: {exception.Message}");
            logger.LogError("Replaying AcoustID failed, and the data in use is as it was: {Message}", exception.Message);
            return false;
        }
        finally
        {
            acoustIdBuild = null;
            Report(building: null);
        }
    }

    private static string Took(TimeSpan time) =>
        time.TotalSeconds < 100 ? $"{Math.Max(1, Math.Round(time.TotalSeconds)):0} seconds" : $"{time.TotalMinutes:0.0} minutes";

    private void SwapAcoustId(AcoustIdStore store)
    {
        var old = state.AcoustId;
        state.AcoustId = store;
        old?.Release();
    }

    private async Task RemoveIndexWhenClosedAsync(AcoustIdStore old)
    {
        for (var tries = 0; tries < 120 && !old.Closed; tries++) await Task.Delay(TimeSpan.FromSeconds(1));
        AcoustIdFolder.RemoveOld(settings.DataFolder, state.AcoustId?.Folder);
    }

    private void Swap(MusicBrainzStore store)
    {
        var old = state.MusicBrainz;
        state.MusicBrainz = store;
        old?.Retire();
    }

    /// <summary>Deletes a replaced build once the requests still reading it have finished and it has closed.</summary>
    private async Task RemoveWhenClosedAsync(string folder, MusicBrainzStore old)
    {
        for (var tries = 0; tries < 120 && !old.Closed; tries++) await Task.Delay(TimeSpan.FromSeconds(1));
        MusicBrainzFolder.RemoveOld(settings.DataFolder, state.MusicBrainz?.Folder);
    }

    /// <summary>Puts what the data is, and how a build is going, in the status.</summary>
    private void Report((string Export, double Percent)? building)
    {
        var store = state.MusicBrainz;
        var acoustId = state.AcoustId;
        var mb = store is null ? null : new MusicBrainzData(store.Manifest.Export, store.RecordingCount, store.ReleaseCount, store.Manifest.DiscIds);
        var replaying = acoustIdBuild;
        var downloading = downloadingBox;
        BuildProgress? progress = building is { } b
            ? new BuildProgress("musicbrainz", $"Building the MusicBrainz data from export {b.Export}.", b.Percent)
            : downloading is { } d
                ? new BuildProgress("downloading", $"Downloading MusicBrainz export {d.Item1}.", d.Item2)
            : replaying is { } r
                ? new BuildProgress("acoustid", r.Message, r.Percent)
                : store is null
                    ? new BuildProgress("waiting", !HasExport()
                        ? $"The data hasn't been built yet: there's no MusicBrainz export in {settings.DownloadsFolder} to build from."
                        : "The data hasn't been built yet: its first build is about to start.")
                    : acoustId is null
                        ? new BuildProgress("waiting", $"The MusicBrainz data is built, so recordings and releases can be looked up by MBID. Fingerprint lookups need the AcoustID data: there's nothing yet to build it from: {acoustIdFrom.Where}.")
                        : null;
        state.Data = new DataStatus(
            Ready: store is not null && acoustId is not null,
            MusicBrainz: mb,
            AcoustId: acoustId is null ? null : new AcoustIdData(acoustId.Manifest.Through, acoustId.Manifest.Docs),
            Built: store?.Manifest.Built,
            Refreshing: (building is not null || replaying is not null || downloading is not null) && store is not null && acoustId is not null,
            LastRefresh: lastRefresh,
            Build: progress);
    }

    /// <summary>Whether there's an export in the downloads folder to build from, as far as can be told.</summary>
    private bool HasExport()
    {
        try
        {
            return MusicBrainzFolder.Newest(settings.DownloadsFolder) is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        var store = state.MusicBrainz;
        state.MusicBrainz = null;
        store?.Retire();
        var index = state.AcoustId;
        state.AcoustId = null;
        index?.Release();
    }

    /// <summary>Progress reported on the thread doing the work, not posted elsewhere.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
