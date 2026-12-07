using Microsoft.Extensions.Logging;

namespace Strongthium.MusicId;

/// <summary>
/// Looks for a newer music-id on GitHub a minute after the server starts and then once a day, and reports it in
/// <c>/v1/status</c>. With <c>--auto-update</c> it installs it too; running under a service manager, the server then stops
/// with <see cref="RestartCode"/> so that the service manager starts the new version (systemd's Restart=on-failure, and the
/// Windows service's failure actions, which service install sets). Run by hand, the new version is used from its next
/// start.
/// </summary>
internal sealed class UpdateChecker(Settings settings, ServerState state, ILogger logger,
    Func<CancellationToken, Task<Release>> latest, Func<Release, CancellationToken, Task> install, bool underServiceManager)
{
    public static readonly TimeSpan First = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Every = TimeSpan.FromDays(1);

    /// <summary>The exit code that has the service manager start the server again, on its new version.</summary>
    public const int RestartCode = 3;

    private Version? installed;

    /// <summary>Checks once. Returns true when a newer version was installed and the server should stop to be started
    /// again on it.</summary>
    public async Task<bool> CheckAsync(CancellationToken stop)
    {
        Release release;
        try
        {
            release = await latest(stop);
        }
        catch (Exception exception) when (Updater.IsExpected(exception) && !stop.IsCancellationRequested)
        {
            logger.LogWarning("Couldn't look for a newer music-id: {Reason} It's tried again tomorrow.", Updater.Explain(exception, Environment.ProcessPath ?? "music-id"));
            return false;
        }
        if (release.Version <= Updater.RunningVersion)
        {
            state.UpdateAvailable = null;
            return false;
        }
        if (state.UpdateAvailable != release.Version)
            logger.LogInformation("music-id {Version} is available: {Page}{How}", release.Version.ToString(4), release.Page,
                settings.AutoUpdate ? "" : ". music-id update installs it, or --auto-update on installs new versions by itself.");
        state.UpdateAvailable = release.Version;
        if (!settings.AutoUpdate || installed == release.Version) return false;

        try
        {
            await install(release, stop);
        }
        catch (Exception exception) when (Updater.IsExpected(exception) && !stop.IsCancellationRequested)
        {
            logger.LogError("Couldn't install music-id {Version}, so this one goes on: {Reason}", release.Version.ToString(4), Updater.Explain(exception, Environment.ProcessPath ?? "music-id"));
            return false;
        }
        installed = release.Version;
        if (underServiceManager)
        {
            logger.LogInformation("Installed music-id {Version}; stopping, so the service manager starts it.", release.Version.ToString(4));
            return true;
        }
        logger.LogInformation("Installed music-id {Version}; it's used from the next start.", release.Version.ToString(4));
        return false;
    }

    /// <summary>Checks after <see cref="First"/> and then every <see cref="Every"/>; calls <paramref name="restart"/> when
    /// a new version is installed and the server should stop for it.</summary>
    public async Task RunAsync(Action restart, CancellationToken stop)
    {
        try
        {
            await Task.Delay(First, stop);
            while (!stop.IsCancellationRequested)
            {
                if (await CheckAsync(stop))
                {
                    restart();
                    return;
                }
                await Task.Delay(Every, stop);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
