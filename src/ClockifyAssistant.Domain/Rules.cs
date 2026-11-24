using System.Security.Cryptography;
using System.Text;

namespace ClockifyAssistant.Domain;

public static class WorkDayStateMachine
{
    private static readonly Dictionary<WorkDayStatus, WorkDayStatus[]> Allowed = new()
    {
        [WorkDayStatus.Draft] = [WorkDayStatus.AwaitingApproval],
        [WorkDayStatus.AwaitingApproval] = [WorkDayStatus.Draft, WorkDayStatus.Approved, WorkDayStatus.AwaitingApproval],
        [WorkDayStatus.Approved] = [WorkDayStatus.Syncing, WorkDayStatus.Draft, WorkDayStatus.RevisionRequired],
        [WorkDayStatus.Syncing] = [WorkDayStatus.Synced, WorkDayStatus.PartiallySynced, WorkDayStatus.SyncFailed],
        [WorkDayStatus.PartiallySynced] = [WorkDayStatus.Syncing, WorkDayStatus.RevisionRequired],
        [WorkDayStatus.SyncFailed] = [WorkDayStatus.Syncing, WorkDayStatus.RevisionRequired],
        [WorkDayStatus.Synced] = [WorkDayStatus.RevisionRequired],
        [WorkDayStatus.RevisionRequired] = [WorkDayStatus.Draft, WorkDayStatus.AwaitingApproval],
    };

    public static bool CanTransition(WorkDayStatus from, WorkDayStatus to) =>
        Allowed.TryGetValue(from, out var next) && next.Contains(to);
}

public sealed record DayRule(bool IsWorking, int TargetMinutes, DayKind Kind, string? Reason);

public static class WorkingCalendar
{
    /// <summary>Resolves whether a date is a working day and its target, applying exceptions and Latvian public holidays.</summary>
    public static DayRule Resolve(DateOnly date, int defaultTarget, IEnumerable<CalendarException> exceptions)
    {
        var ex = exceptions.Where(e => date >= e.From && date <= e.To).OrderByDescending(e => e.Id).FirstOrDefault();
        if (ex is not null)
        {
            return ex.Kind switch
            {
                DayKind.WeekendWork or DayKind.Workday => new(true, ex.TargetMinutesOverride ?? defaultTarget, ex.Kind, ex.Reason),
                _ => new(ex.TargetMinutesOverride is > 0, ex.TargetMinutesOverride ?? 0, ex.Kind, ex.Reason),
            };
        }

        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return new(false, 0, DayKind.DayOff, "выходной");

        var holiday = LatvianHolidays.NameOf(date);
        if (holiday is not null) return new(false, 0, DayKind.Holiday, holiday);

        return new(true, defaultTarget, DayKind.Workday, null);
    }
}

public static class LatvianHolidays
{
    public static string? NameOf(DateOnly d)
    {
        var fixedDays = new Dictionary<(int, int), string>
        {
            [(1, 1)] = "Новый год", [(5, 1)] = "День труда", [(5, 4)] = "День восстановления независимости",
            [(6, 23)] = "Лиго", [(6, 24)] = "Янов день", [(11, 18)] = "День провозглашения ЛР",
            [(12, 24)] = "Сочельник", [(12, 25)] = "Рождество", [(12, 26)] = "Второй день Рождества",
            [(12, 31)] = "Канун Нового года",
        };
        if (fixedDays.TryGetValue((d.Month, d.Day), out var name)) return name;

        var easter = EasterSunday(d.Year);
        if (d == easter.AddDays(-2)) return "Страстная пятница";
        if (d == easter.AddDays(1)) return "Пасхальный понедельник";

        // Transfer: if 4 May or 18 Nov falls on a weekend, the next Monday is a holiday.
        foreach (var (m, day) in new[] { (5, 4), (11, 18) })
        {
            var h = new DateOnly(d.Year, m, day);
            if (h.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                var monday = h.AddDays(h.DayOfWeek == DayOfWeek.Saturday ? 2 : 1);
                if (d == monday) return "Перенесённый праздник";
            }
        }
        return null;
    }

    public static DateOnly EasterSunday(int year)
    {
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = (19 * a + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31, day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateOnly(year, month, day);
    }
}

public readonly record struct Interval(DateTime Start, DateTime End)
{
    public bool Overlaps(Interval o) => Start < o.End && o.Start < End;
    public TimeSpan Length => End - Start;
}

public sealed record AllocationRequest(int Key, int DurationSeconds, DateTime? FixedStartUtc);

/// <summary>
/// Reconstructs a plausible schedule: places entries into free gaps of the working window,
/// avoiding busy intervals (manual Clockify entries, running timer). Overflow continues after the window end.
/// </summary>
public static class TimeAllocator
{
    public static Dictionary<int, Interval> Allocate(
        DateTime windowStartUtc, DateTime windowEndUtc, IReadOnlyList<Interval> busy, IReadOnlyList<AllocationRequest> requests)
    {
        var result = new Dictionary<int, Interval>();
        var occupied = busy.OrderBy(b => b.Start).ToList();

        foreach (var r in requests.Where(r => r.FixedStartUtc is not null).OrderBy(r => r.FixedStartUtc))
        {
            var start = FindSlot(r.FixedStartUtc!.Value, r.DurationSeconds, occupied);
            Place(r.Key, start, r.DurationSeconds);
        }

        foreach (var r in requests.Where(r => r.FixedStartUtc is null))
        {
            var start = FindSlot(windowStartUtc, r.DurationSeconds, occupied);
            Place(r.Key, start, r.DurationSeconds);
        }
        return result;

        void Place(int key, DateTime start, int seconds)
        {
            var iv = new Interval(start, start.AddSeconds(seconds));
            result[key] = iv;
            occupied.Add(iv);
            occupied.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
    }

    private static DateTime FindSlot(DateTime from, int seconds, List<Interval> occupied)
    {
        var cursor = from;
        foreach (var b in occupied.OrderBy(o => o.Start))
        {
            if (b.End <= cursor) continue;
            if (cursor.AddSeconds(seconds) <= b.Start) return cursor;
            if (b.End > cursor) cursor = b.End;
        }
        return cursor;
    }
}

public static class PayloadHasher
{
    public static string Hash(IEnumerable<TimesheetRevisionEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries.OrderBy(e => e.Number))
            sb.Append($"{e.WorkEntryId}|{e.ProjectExternalId}|{e.TaskExternalId}|{e.Description}|{e.DurationSeconds}|{e.StartUtc:O}|{e.EndUtc:O}|{e.Operation}\n");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static string RemoteFingerprint(string? projectId, string? description, DateTime start, DateTime? end) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{projectId}|{description?.Trim()}|{start.ToUniversalTime():yyyy-MM-ddTHH:mm:ss}|{end?.ToUniversalTime():yyyy-MM-ddTHH:mm:ss}")))[..16];
}

public static class TextNormalizer
{
    /// <summary>Descriptions are lowercase; project and client names are preserved elsewhere.</summary>
    public static string Description(string s) => string.Join(' ', s.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    public static string Key(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    public static string FormatMinutes(int seconds)
    {
        var m = (int)Math.Round(seconds / 60.0);
        var sign = m < 0 ? "-" : "";
        m = Math.Abs(m);
        return m >= 60 ? $"{sign}{m / 60} ч {m % 60:00} мин" : $"{sign}{m} мин";
    }
}
