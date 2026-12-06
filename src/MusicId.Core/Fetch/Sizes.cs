using System.Globalization;

namespace Strongthium.MusicId.Fetch;

/// <summary>Sizes and times as people read them. Sizes are in decimal units (1 GB is 1,000,000,000 bytes), as download
/// sites give them.</summary>
public static class Sizes
{
    private static readonly string[] Units = ["KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes)
    {
        if (bytes < 1000) return bytes == 1 ? "1 byte" : $"{bytes} bytes";
        double value = bytes;
        var unit = -1;
        while (value >= 999.5 && unit < Units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        var digits = value >= 99.95 ? 0 : value >= 9.995 ? 1 : 2;
        return value.ToString("F" + digits, CultureInfo.InvariantCulture) + " " + Units[unit];
    }

    public static string Speed(double bytesPerSecond) => Format((long)bytesPerSecond) + "/s";

    /// <summary>"under a minute", "12 min", "7 h 20 min", "3 days 4 h".</summary>
    public static string Duration(TimeSpan time)
    {
        if (time < TimeSpan.FromMinutes(1)) return "under a minute";
        if (time < TimeSpan.FromHours(1)) return $"{(int)Math.Round(time.TotalMinutes)} min";
        if (time < TimeSpan.FromDays(2)) return $"{(int)time.TotalHours} h {time.Minutes} min";
        return $"{(int)time.TotalDays} days {time.Hours} h";
    }

    public static string Count(int count) => count.ToString("N0", CultureInfo.InvariantCulture);
}
