using Microsoft.Extensions.Logging;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId;

/// <summary>
/// Keeps the server's data: opens the MusicBrainz build in use when it starts, and builds a newer export as soon as one
/// is in the downloads folder (music-id-fetch's folder, or the data folder's own), beside the one in use, switching to
/// it once it's finished. The status says how the build is going.
/// </summary>
internal sealed class DataManager(Settings settings, ServerState state, ILogger logger) : IDisposable
{
    /// <summary>How often the downloads folder is looked at for a newer export.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(30);

    private RefreshOutcome? lastRefresh;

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

    /// <summary>Builds the newest downloaded export, if it's newer than the build in use. Returns whether there was
    /// one to build and it was built.</summary>
    public bool BuildIfNewer(CancellationToken stop)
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
        var mb = store is null ? null : new MusicBrainzData(store.Manifest.Export, store.RecordingCount, store.ReleaseCount);
        BuildProgress progress = building is { } b
            ? new BuildProgress("musicbrainz", $"Building the MusicBrainz data from export {b.Export}.", b.Percent)
            : store is null
                ? new BuildProgress("waiting", $"The data hasn't been built yet: there's no MusicBrainz export in {settings.DownloadsFolder} to build from.")
                : new BuildProgress("acoustid", "The MusicBrainz data is built, so recordings and releases can be looked up by MBID. Fingerprint lookups and searches need the AcoustID data, which this version doesn't build yet.");
        state.Data = new DataStatus(
            Ready: false,
            MusicBrainz: mb,
            AcoustId: null,
            Built: store?.Manifest.Built,
            Refreshing: building is not null && store is not null,
            LastRefresh: lastRefresh,
            Build: progress);
    }

    public void Dispose()
    {
        var store = state.MusicBrainz;
        state.MusicBrainz = null;
        store?.Retire();
    }

    /// <summary>Progress reported on the thread doing the work, not posted elsewhere.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
