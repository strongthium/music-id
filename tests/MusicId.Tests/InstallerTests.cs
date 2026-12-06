namespace Strongthium.MusicId.Tests;

/// <summary>What service install writes. Installing for real needs root or an administrator, and changes the machine,
/// so the tests check what it would write.</summary>
public sealed class InstallerTests
{
    [Fact]
    public void The_unit_for_the_default_data_folder_is_the_one_in_deploy()
    {
        var template = Installer.UnitTemplate();
        Assert.Contains("[Service]", template);
        var unit = Installer.SystemdUnit(template, "/var/lib/music-id", dotnetRoot: null);

        Assert.StartsWith("# Written by music-id service install", unit);
        Assert.DoesNotContain("useradd", unit);
        Assert.Contains("\nExecStart=/opt/music-id/music-id serve --data /var/lib/music-id\n", unit);
        Assert.Contains("\nStateDirectory=music-id\n", unit);
        Assert.Contains("\nWorkingDirectory=/var/lib/music-id\n", unit);
        Assert.Contains("\nReadWritePaths=/opt/music-id\n", unit);
        Assert.Contains("\nUser=music-id\n", unit);
        Assert.DoesNotContain("DOTNET_ROOT", unit);
        Assert.DoesNotContain("\r", unit);
        Assert.EndsWith("WantedBy=multi-user.target\n", unit);
    }

    [Fact]
    public void The_unit_for_another_data_folder_lets_the_service_write_there()
    {
        var unit = Installer.SystemdUnit(Installer.UnitTemplate(), "/srv/music-id", dotnetRoot: "/opt/dotnet");

        Assert.Contains("\nExecStart=/opt/music-id/music-id serve --data /srv/music-id\nEnvironment=DOTNET_ROOT=/opt/dotnet\n", unit);
        Assert.DoesNotContain("StateDirectory", unit);
        Assert.Contains("\nWorkingDirectory=/srv/music-id\n", unit);
        Assert.Contains("\nReadWritePaths=/opt/music-id\nReadWritePaths=/srv/music-id\n", unit);
    }

    [Theory]
    [InlineData("/home/someone/music-id", "home folders")]
    [InlineData("/root/music-id", "home folders")]
    [InlineData("/srv/music id", "spaces")]
    [InlineData("/srv/music%id", "percent")]
    public void Says_which_folders_the_service_cant_use(string path, string said) =>
        Assert.Contains(said, Installer.LinuxPathProblem(path));

    [Fact]
    public void A_plain_folder_is_fine_for_the_service() => Assert.Null(Installer.LinuxPathProblem("/srv/music-id"));

    [Fact]
    public void The_Windows_service_runs_serve_with_its_data_folder() =>
        Assert.Equal("\"C:\\Program Files\\Strongthium\\music-id\\music-id.exe\" serve --service --data \"C:\\ProgramData\\music-id\"",
            Installer.WindowsCommandLine(@"C:\Program Files\Strongthium\music-id\music-id.exe", @"C:\ProgramData\music-id"));
}
