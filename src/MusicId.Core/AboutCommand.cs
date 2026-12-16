namespace Strongthium.MusicId;

/// <summary><c>about</c> and <c>update</c> for the command-line programs: Strongthium, the program, the data's licenses,
/// and whether there's a newer version of it.</summary>
/// <param name="program">The program's name, which is also its file's name without <c>.exe</c>.</param>
/// <param name="description">What it does, after its name and version.</param>
/// <param name="data">What it says about the data and its licenses.</param>
/// <param name="afterUpdate">What to do once it's updated, if anything: a server that's running goes on running the old
/// version until it's restarted.</param>
public sealed class AboutCommand(string program, string description, string data, string? afterUpdate = null)
{
    public const string Strongthium = """
        Strongthium Labs makes small, focused software that does one job well, for the people who keep
        machines running. Everyone else is centralizing and harvesting data. We make software that runs on
        your own machines instead: your data and your keys never pass through us, and everything it does is
        shown, with the reason why.

        More from Strongthium, each with a free edition and no time limit:

          Strongthium Guard     a firewall for Linux servers     https://strongthium.com/linux-server-firewall
          Strongthium Mail      a mail server of your own        https://strongthium.com/self-hosted-mail-server
          Strongthium Chat      live chat you host yourself      https://strongthium.com/self-hosted-live-chat
          Strongthium Remote    an SSH client for Windows        https://strongthium.com/windows-ssh-client
          Strongthium SMS       your Twilio texts on Windows     https://strongthium.com/twilio-sms-desktop-app
          Strongthium Work      time tracking and invoicing      https://strongthium.com/time-tracking-invoicing-software
          Strongthium Registry  a Windows registry editor        https://strongthium.com/windows-registry-editor
          Strongthium DotCF     a CFML server on .NET            https://strongthium.com/cfml-server
          Strongthium Music     a self-hosted music server       https://strongthium.com/self-hosted-music-server
          Strongthium Convey    video conferencing for Windows   https://strongthium.com/video-conferencing-dial-up-modem

        Website   https://strongthium.com
        Our tools https://github.com/strongthium
        Security  https://github.com/strongthium/.github/blob/main/SECURITY.md
        """;

    /// <summary>The updater for this program's releases.</summary>
    public Updater NewUpdater()
    {
        var system = OperatingSystem.IsWindows() ? "win" : "linux";
        return new Updater(Updater.NewClient(program), "strongthium/music-id",
            version => $"music-id-{version}-{system}-x64-needs-dotnet.zip",
            OperatingSystem.IsWindows() ? $"{program}.exe" : program);
    }

    public async Task<int> AboutAsync(bool yes)
    {
        Console.WriteLine($"{program} {Updater.RunningVersion.ToString(4)}: {description}");
        Console.WriteLine("Free and open source, under the MIT license: https://github.com/strongthium/music-id");
        Console.WriteLine();
        Console.WriteLine(data);
        Console.WriteLine();
        Console.WriteLine(Strongthium);
        Console.WriteLine();
        return await CheckAsync(install: false, yes);
    }

    public Task<int> UpdateAsync(bool yes) => CheckAsync(install: true, yes);

    /// <summary>Says whether there's a newer version; offers to install it when someone is there to answer.</summary>
    private async Task<int> CheckAsync(bool install, bool yes)
    {
        var updater = NewUpdater();
        var running = Environment.ProcessPath ?? "";
        try
        {
            Console.WriteLine("Asking GitHub for the latest version...");
            var release = await updater.LatestAsync();
            var latest = release.Version.ToString(4);
            if (release.Version <= Updater.RunningVersion)
            {
                Console.WriteLine(release.Version == Updater.RunningVersion ? "You have the latest version." : $"This is newer than the latest release, {latest}.");
                return 0;
            }

            Console.WriteLine($"Version {latest} is out. You have {Updater.RunningVersion.ToString(4)}. What's new: {release.Page}");
            if (!yes)
            {
                if (Console.IsInputRedirected)
                {
                    if (install) Console.Error.WriteLine("update asks before it changes anything; pass --yes when nobody is there to answer.");
                    return install ? 1 : 0;
                }
                Console.Write($"Update to {latest} now? It's checked against the release's checksums first. [y/N] ");
                if (!(Console.ReadLine() ?? "").Trim().StartsWith('y')) return 0;
            }
            await updater.InstallAsync(release, running);
            Console.WriteLine($"Updated to {latest}.");
            if (afterUpdate is not null) Console.WriteLine(afterUpdate);
            return 0;
        }
        catch (Exception exception) when (Updater.IsExpected(exception))
        {
            Console.Error.WriteLine(Updater.Explain(exception, running));
            Console.Error.WriteLine($"The releases are at {updater.ReleasesPage}");
            return 1;
        }
    }
}
