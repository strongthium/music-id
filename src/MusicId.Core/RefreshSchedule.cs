namespace Strongthium.MusicId;

/// <summary>
/// When to ask MusicBrainz for a newer export. MusicBrainz makes a full export on certain days (Wednesdays and Saturdays),
/// named by its date. So once one of the refresh days has come, an export older than it is out of date, and MusicBrainz
/// is asked until the newer one is there. When it isn't there yet, it's asked again some hours later, not every time.
/// </summary>
public static class RefreshSchedule
{
    /// <summary>How long to wait after finding nothing newer (or failing) before asking again.</summary>
    public static readonly TimeSpan QuietAfterNothingNew = TimeSpan.FromHours(3);

    /// <summary>The date an export is named by (<c>20261205-002220</c> is 5 December 2026), or null.</summary>
    public static DateOnly? ExportDate(string? export) =>
        export is { Length: >= 8 } && DateOnly.TryParseExact(export[..8], "yyyyMMdd", out var date) ? date : null;

    /// <summary>The latest refresh day on or before <paramref name="today"/>; null when there are none.</summary>
    public static DateOnly? LatestRefreshDay(DateOnly today, IReadOnlyCollection<DayOfWeek> days)
    {
        for (var back = 0; back < 7; back++)
            if (days.Contains(today.AddDays(-back).DayOfWeek)) return today.AddDays(-back);
        return null;
    }

    /// <summary>
    /// Whether to ask MusicBrainz for its latest export now: when there's none here yet, or when a refresh day has come
    /// since the newest export here was made; but not within <see cref="QuietAfterNothingNew"/> of asking and finding
    /// nothing newer. Times are UTC, as the export names are.
    /// </summary>
    public static bool MusicBrainzDue(DateTimeOffset now, IReadOnlyCollection<DayOfWeek> days, string? newestHere, DateTimeOffset? nothingNewAt)
    {
        if (nothingNewAt is { } asked && now - asked < QuietAfterNothingNew) return false;
        if (ExportDate(newestHere) is not { } have) return true;
        return LatestRefreshDay(DateOnly.FromDateTime(now.UtcDateTime), days) is { } day && day > have;
    }
}
