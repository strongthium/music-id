using Microsoft.Extensions.Logging;
using Strongthium.MusicId.AcoustId;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId;

/// <summary>
/// Keeps the server's data: opens the MusicBrainz build and the AcoustID index in use when it starts, builds a newer
/// export as soon as one is in the downloads folder (music-id-fetch's folder, or the data folder's own), and replays
/// AcoustID's days as they're downloaded. Each is built beside the one in use and switched to once it's finished. The
/// status says how the build is going.
/// </summary>
internal sealed class DataManager(Settings settings, ServerState state, ILogger logger) : IDisposable
{
    /// <summary>How often the downloads folder is looked at for a newer export.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(30);

    private RefreshOutcome? lastRefresh;
    private volatile Tuple<string, double>? acoustIdBuildBox;

    private (string Message, double Percent)? acoustIdBuild
    {
        get => acoustIdBuildBox is { } box ? (box.Item1, box.Item2) : null;
        set => acoustIdBuildBox = value is { } v ? Tuple.Create(v.Message, v.Percent) : null;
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

        var index = AcoustIdFolder.Current(settings.DataFolder);
        if (index is not null)
        {
            try
            {
                SwapAcoustId(new AcoustIdStore(index, AcoustIdFolder.ArchiveFolder(settings.DataFolder)));
                logger.LogInformation("AcoustID data: through {Through:yyyy-MM-dd}, {Docs:N0} fingerprints of {Tracks:N0} linked AcoustIDs, built {Built:yyyy-MM-dd HH:mm}",
                    state.AcoustId!.Manifest.Through, state.AcoustId.Manifest.Docs, state.AcoustId.Manifest.Tracks, state.AcoustId.Manifest.Built.ToLocalTime());
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                logger.LogWarning("The AcoustID index in {Folder} can't be used, so it's built again: {Message}", index, exception.Message);
                index = null;
            }
        }
        AcoustIdFolder.RemoveOld(settings.DataFolder, index);
        Report(building: null);
    }

    /// <summary>Looks for a newer export now, and every <see cref="LookEvery"/>, until stopped.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Run(() => BuildIfNewer(stop), CancellationToken.None);
            try
            {
                await Task.Delay(LookEvery, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Builds the newest downloaded export, if it's newer than the build in use, and replays the AcoustID
    /// days downloaded since the last replay. Returns whether there was anything to build and it was built.</summary>
    public bool BuildIfNewer(CancellationToken stop)
    {
        var musicBrainz = BuildMusicBrainz(stop);
        if (stop.IsCancellationRequested) return musicBrainz;
        var acoustId = BuildAcoustId(stop);
        return musicBrainz || acoustId;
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

        logger.LogInformation("Building the MusicBrainz data from export {Export}{Genres}...", export.Name, export.Derived is null ? ", without genres (mbdump-derived isn't downloaded)" : "");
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
        if (!AcoustIdFolder.HasWork(settings.DataFolder, settings.DownloadsFolder))
        {
            if (state.AcoustId is null) logger.LogInformation("There are no AcoustID days in {Downloads} yet to replay.", settings.DownloadsFolder);
            return false;
        }

        logger.LogInformation("Replaying the downloaded AcoustID days and building the fingerprint index...");
        var started = DateTimeOffset.UtcNow;
        var percent = -1.0;
        acoustIdBuild = ("Replaying AcoustID's days.", 0);
        Report(building: null);
        try
        {
            var folder = AcoustIdFolder.Build(settings.DataFolder, settings.DownloadsFolder, (fraction, message) =>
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
            lastRefresh = new RefreshOutcome(DateTimeOffset.UtcNow, true, $"Replayed AcoustID through {store.Manifest.Through:yyyy-MM-dd} in {(DateTimeOffset.UtcNow - started).TotalMinutes:0.0} minutes.");
            logger.LogInformation("Replayed AcoustID through {Through:yyyy-MM-dd} in {Minutes:0.0} minutes: {Docs:N0} fingerprints of {Tracks:N0} linked AcoustIDs indexed, of {All:N0} kept",
                store.Manifest.Through, (DateTimeOffset.UtcNow - started).TotalMinutes, store.Manifest.Docs, store.Manifest.Tracks, store.Manifest.Fingerprints);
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
        var mb = store is null ? null : new MusicBrainzData(store.Manifest.Export, store.RecordingCount, store.ReleaseCount);
        var replaying = acoustIdBuild;
        BuildProgress? progress = building is { } b
            ? new BuildProgress("musicbrainz", $"Building the MusicBrainz data from export {b.Export}.", b.Percent)
            : replaying is { } r
                ? new BuildProgress("acoustid", r.Message, r.Percent)
                : store is null
                    ? new BuildProgress("waiting", $"The data hasn't been built yet: there's no MusicBrainz export in {settings.DownloadsFolder} to build from.")
                    : acoustId is null
                        ? new BuildProgress("waiting", $"The MusicBrainz data is built, so recordings and releases can be looked up by MBID. Fingerprint lookups need the AcoustID data: there are no AcoustID days in {settings.DownloadsFolder} yet to replay.")
                        : null;
        state.Data = new DataStatus(
            Ready: store is not null && acoustId is not null,
            MusicBrainz: mb,
            AcoustId: acoustId is null ? null : new AcoustIdData(acoustId.Manifest.Through, acoustId.Manifest.Docs),
            Built: store?.Manifest.Built,
            Refreshing: (building is not null || replaying is not null) && store is not null && acoustId is not null,
            LastRefresh: lastRefresh,
            Build: progress);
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
