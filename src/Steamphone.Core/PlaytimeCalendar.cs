namespace Steamphone.Core;

public enum PeriodKind { Day, Week }

/// <summary>A local day or week. LastDay is inclusive, and the UTC range ends just before EndUtc.</summary>
public sealed record PlaytimePeriod(DateOnly FirstDay, DateOnly LastDay, DateTime StartUtc, DateTime EndUtc);

/// <summary>
/// Splits sessions between local days and weeks in the phone's current time zone. Weeks start on Monday.
/// A session stores its active time, not each active moment. That time is spread evenly between the session's start and
/// its last observation, so the parts always add up to the stored duration. Daylight saving days keep their real length.
/// </summary>
public static class PlaytimeCalendar
{
    public static IReadOnlyList<PlaytimePeriod> Window(PeriodKind kind, DateOnly today, int pagesBack, int count, TimeZoneInfo zone)
    {
        var length = kind == PeriodKind.Day ? 1 : 7;
        var current = kind == PeriodKind.Day ? today : today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var first = current.AddDays(-length * (count - 1 + pagesBack * count));
        return Enumerable.Range(0, count).Select(i =>
        {
            var start = first.AddDays(i * length);
            return new PlaytimePeriod(start, start.AddDays(length - 1),
                StartOfDayUtc(start, zone), StartOfDayUtc(start.AddDays(length), zone));
        }).ToArray();
    }

    public static DateTime StartOfDayUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        // Some zones skip midnight when daylight saving begins. The day then starts at its first valid minute.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        // If midnight happens twice, the day starts the first time.
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    /// <summary>The part of a session's active time that belongs to a UTC range.</summary>
    public static long Share(PlaytimeStats session, DateTime startUtc, DateTime endUtc)
    {
        var start = session.StartedUtcTicks;
        // A clock set backwards can put the last observation before the start.
        var end = Math.Max(start, session.LastObservedUtcTicks);
        if (end == start) return start >= startUtc.Ticks && start < endUtc.Ticks ? session.DurationTicks : 0;
        long Until(long ticks) =>
            (long)((Int128)session.DurationTicks * (Math.Clamp(ticks, start, end) - start) / (end - start));
        return Until(endUtc.Ticks) - Until(startUtc.Ticks);
    }
}
