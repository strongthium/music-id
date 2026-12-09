namespace Strongthium.MusicId.Tests;

/// <summary>The settings: where it listens, the key, the refresh days, the file and the switches.</summary>
public sealed class SettingsTests
{
    [Theory]
    [InlineData("127.0.0.1:7845", true, false)]
    [InlineData("[::1]:7845", true, false)]
    [InlineData("localhost:7845", true, true)]
    [InlineData("*:7845", false, false)]
    [InlineData("0.0.0.0:80", false, false)]
    [InlineData("[::]:7845", false, false)]
    [InlineData("192.0.2.5:7845", false, false)]
    [InlineData("127.0.0.1:0", true, false)]
    public void Reads_listen_addresses(string text, bool loopback, bool localhost)
    {
        Assert.True(ListenAddress.TryParse(text, out var address));
        Assert.Equal(loopback, address.IsLoopback);
        Assert.Equal(localhost, address.IsLocalhost);
    }

    [Theory]
    [InlineData("")]
    [InlineData("7845")]
    [InlineData("::1:7845")]
    [InlineData("music.example:7845")]
    [InlineData("127.0.0.1:70000")]
    [InlineData("127.0.0.1:")]
    [InlineData("127.0.0.1:-1")]
    public void Refuses_listen_addresses_that_arent(string text)
    {
        Assert.False(ListenAddress.TryParse(text, out _));
        Assert.Contains("--listen", new Settings { Listen = text }.Problem());
    }

    [Theory]
    [InlineData("127.0.0.1:7845", "http://127.0.0.1:7845")]
    [InlineData("*:7845", "http://127.0.0.1:7845")]
    [InlineData("[::]:7845", "http://[::1]:7845")]
    [InlineData("[::1]:9000", "http://[::1]:9000")]
    [InlineData("localhost:7845", "http://localhost:7845")]
    public void Says_where_a_client_here_reaches_it(string listen, string url)
    {
        Assert.True(ListenAddress.TryParse(listen, out var address));
        Assert.Equal(url, address.LocalUrl());
    }

    [Fact]
    public void Answers_other_computers_only_with_a_key()
    {
        Assert.Null(new Settings().Problem());
        Assert.Contains("--key", new Settings { Listen = "*:7845" }.Problem());
        Assert.Contains("--key", new Settings { Listen = "192.0.2.5:7845" }.Problem());
        Assert.Null(new Settings { Listen = "*:7845", Key = "a-long-enough-key-123" }.Problem());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("a key with spaces in it")]
    [InlineData("ключ-ключ-ключ-ключ")]
    public void Refuses_keys_that_arent_safe_or_cant_be_sent(string key) =>
        Assert.NotNull(new Settings { Key = key }.Problem());

    [Fact]
    public void Reads_refresh_days()
    {
        Assert.Equal([DayOfWeek.Wednesday, DayOfWeek.Saturday], Settings.ParseDays(["wed", "sat"]));
        Assert.Equal([DayOfWeek.Wednesday, DayOfWeek.Friday], Settings.ParseDays(["FRI", " Wednesday "]));
        Assert.Equal(7, Settings.ParseDays(["daily"]).Count);
        Assert.Empty(Settings.ParseDays(["never"]));
        Assert.Throws<SettingsException>(() => Settings.ParseDays(["we"]));
        Assert.Throws<SettingsException>(() => Settings.ParseDays(["someday"]));
        Assert.Equal("wed,sat", Settings.DaysText([DayOfWeek.Wednesday, DayOfWeek.Saturday]));
        Assert.Equal("daily", Settings.DaysText(Settings.ParseDays(["daily"])));
        Assert.Equal("never", Settings.DaysText([]));
    }

    [Fact]
    public void Keeps_its_settings_in_a_file_in_the_data_folder()
    {
        using var folder = new WorkFolder();
        var settings = new Settings { DataFolder = folder.Path, Listen = "*:9000", Key = "a-long-enough-key-123", RefreshDays = [DayOfWeek.Monday], AutoUpdate = true };
        settings.Save();

        var text = File.ReadAllText(Path.Combine(folder.Path, "music-id.json"));
        Assert.Contains("\"refresh-days\"", text);
        Assert.Contains("\"auto-update\": true", text);
        var read = Settings.Load(folder.Path);
        Assert.Equal("*:9000", read.Listen);
        Assert.Equal("a-long-enough-key-123", read.Key);
        Assert.Equal([DayOfWeek.Monday], read.RefreshDays);
        Assert.True(read.AutoUpdate);
    }

    [Fact]
    public void Without_a_file_it_uses_the_defaults()
    {
        using var folder = new WorkFolder();
        var settings = Settings.Load(folder.Path);
        Assert.Equal("127.0.0.1:7845", settings.Listen);
        Assert.Null(settings.Key);
        Assert.Equal([DayOfWeek.Wednesday, DayOfWeek.Saturday], settings.RefreshDays);
        Assert.False(settings.AutoUpdate);
    }

    [Fact]
    public void An_empty_key_in_the_file_is_no_key()
    {
        using var folder = new WorkFolder();
        File.WriteAllText(Path.Combine(folder.Path, "music-id.json"), """{ "listen": "127.0.0.1:7845", "key": "" }""");
        Assert.Null(Settings.Load(folder.Path).Key);
    }

    [Theory]
    [InlineData("""{ "port": 80 }""", "port")]
    [InlineData("""{ "listen": """, "couldn't be read")]
    [InlineData("""{ "refresh-days": ["someday"] }""", "someday")]
    public void Says_what_it_cant_take_in_the_file(string json, string said)
    {
        using var folder = new WorkFolder();
        File.WriteAllText(Path.Combine(folder.Path, "music-id.json"), json);
        Assert.Contains(said, Assert.Throws<SettingsException>(() => Settings.Load(folder.Path)).Message);
    }

    [Fact]
    public void Switches_win_over_the_file()
    {
        using var folder = new WorkFolder();
        new Settings { DataFolder = folder.Path, Key = "a-long-enough-key-123", AutoUpdate = true }.Save();
        string[] args = ["--listen", "[::1]:9000", "--key", "none", "--refresh-days", "daily", "--auto-update", "off", "--data", folder.Path];
        var switches = new SettingsSwitches();
        for (var i = 0; i < args.Length; i++) Assert.True(switches.TryTake(args, ref i));

        var settings = Settings.Load(switches.Data!);
        switches.ApplyTo(settings);
        Assert.Equal("[::1]:9000", settings.Listen);
        Assert.Null(settings.Key);
        Assert.Equal(7, settings.RefreshDays.Count);
        Assert.False(settings.AutoUpdate);
        Assert.True(switches.ChangesFile);
    }

    [Fact]
    public void The_AcoustID_data_comes_from_Strongthiums_published_set_unless_another_is_given()
    {
        using var folder = new WorkFolder();
        var settings = Settings.Load(folder.Path);
        Assert.Equal(Settings.DefaultAcoustIdFrom, settings.AcoustIdFrom);
        Assert.Null(settings.Problem());
        settings.Save();
        Assert.Equal(Settings.DefaultAcoustIdFrom, Settings.Load(folder.Path).AcoustIdFrom);

        string[] args = ["--acoustid-from", "https://data.example/music-id/"];
        var switches = new SettingsSwitches();
        var i = 0;
        Assert.True(switches.TryTake(args, ref i));
        Assert.True(switches.ChangesFile);
        switches.ApplyTo(settings);
        Assert.Null(settings.Problem());
        settings.Save();
        Assert.Contains("\"acoustid-from\": \"https://data.example/music-id/\"", File.ReadAllText(settings.FilePath));
        Assert.Equal("https://data.example/music-id/", Settings.Load(folder.Path).AcoustIdFrom);

        new SettingsSwitches { AcoustIdFrom = Path.Combine(folder.Path, "published") }.ApplyTo(settings);
        Assert.Equal(Path.Combine(folder.Path, "published"), settings.AcoustIdFrom);
        Assert.Contains("--acoustid-from", new Settings { AcoustIdFrom = "published" }.Problem());
        Assert.Contains("--acoustid-from", new Settings { AcoustIdFrom = "https://" }.Problem());

        new SettingsSwitches { AcoustIdFrom = "none" }.ApplyTo(settings);
        settings.Save();
        Assert.Contains("\"acoustid-from\": \"none\"", File.ReadAllText(settings.FilePath));
        Assert.Null(Settings.Load(folder.Path).AcoustIdFrom);

        new SettingsSwitches { AcoustIdFrom = "default" }.ApplyTo(settings);
        Assert.Equal(Settings.DefaultAcoustIdFrom, settings.AcoustIdFrom);
    }

    [Theory]
    [InlineData("""{ "acoustid-from": "" }""")]
    [InlineData("""{ "listen": "127.0.0.1:7845" }""")]
    public void A_file_written_before_the_default_keeps_replaying_the_daily_files(string json)
    {
        using var folder = new WorkFolder();
        File.WriteAllText(Path.Combine(folder.Path, "music-id.json"), json);
        Assert.Null(Settings.Load(folder.Path).AcoustIdFrom);
    }

    [Fact]
    public void The_downloads_folder_is_the_data_folders_own_unless_one_is_given()
    {
        using var folder = new WorkFolder();
        var settings = Settings.Load(folder.Path);
        Assert.Null(settings.Downloads);
        Assert.Equal(Path.Combine(folder.Path, "downloads"), settings.DownloadsFolder);

        var fetched = Path.Combine(folder.Path, "fetched");
        string[] args = ["--downloads", fetched];
        var switches = new SettingsSwitches();
        var i = 0;
        Assert.True(switches.TryTake(args, ref i));
        Assert.True(switches.ChangesFile);
        switches.ApplyTo(settings);
        settings.Save();
        Assert.Contains("\"downloads\"", File.ReadAllText(settings.FilePath));
        Assert.Equal(fetched, Settings.Load(folder.Path).DownloadsFolder);

        new SettingsSwitches { Downloads = "default" }.ApplyTo(settings);
        settings.Save();
        Assert.Null(Settings.Load(folder.Path).Downloads);
    }

    [Fact]
    public void A_relative_downloads_folder_in_the_file_is_beside_the_settings()
    {
        using var folder = new WorkFolder();
        File.WriteAllText(Path.Combine(folder.Path, "music-id.json"), """{ "downloads": "fetched" }""");
        Assert.Equal(Path.Combine(folder.Path, "fetched"), Settings.Load(folder.Path).DownloadsFolder);
    }

    [Fact]
    public void A_bare_auto_update_turns_it_on_and_leaves_the_next_switch()
    {
        string[] args = ["--auto-update", "--listen", "127.0.0.1:1"];
        var switches = new SettingsSwitches();
        var i = 0;
        Assert.True(switches.TryTake(args, ref i));
        Assert.Equal(0, i);
        Assert.True(switches.AutoUpdate);
        i++;
        Assert.True(switches.TryTake(args, ref i));
        Assert.Equal("127.0.0.1:1", switches.Listen);
    }

    [Fact]
    public void A_switch_without_its_value_is_said()
    {
        string[] args = ["--listen"];
        var i = 0;
        Assert.Contains("--listen", Assert.Throws<ArgumentException>(() => new SettingsSwitches().TryTake(args, ref i)).Message);
    }

    [Fact]
    public void Only_one_copy_has_a_data_folder()
    {
        using var folder = new WorkFolder();
        using (var first = FolderLock.TryTake(folder.Path))
        {
            Assert.NotNull(first);
            Assert.Null(FolderLock.TryTake(folder.Path));
        }
        using var again = FolderLock.TryTake(folder.Path);
        Assert.NotNull(again);
    }
}
