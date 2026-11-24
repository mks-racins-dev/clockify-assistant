using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace ClockifyAssistant.Application;

/// <summary>Conversions between UTC and the user's local (Europe/Riga) time, DST-aware.</summary>
public sealed partial class TimeContext(IClock clock, IOptions<AppOptions> options)
{
    public TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);

    public DateTime NowUtc => clock.UtcNow;
    public DateTime NowLocal => TimeZoneInfo.ConvertTimeFromUtc(clock.UtcNow, Zone);
    public DateOnly Today => DateOnly.FromDateTime(NowLocal);

    public DateTime ToUtc(DateOnly date, TimeOnly time) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified), Zone);

    public DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    public (DateTime StartUtc, DateTime EndUtc) DayRangeUtc(DateOnly date) =>
        (ToUtc(date, TimeOnly.MinValue), ToUtc(date.AddDays(1), TimeOnly.MinValue));

    /// <summary>Parses "сегодня", "вчера", "позавчера", "завтра", dd.mm, dd.mm.yyyy, yyyy-mm-dd.</summary>
    public DateOnly? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().ToLowerInvariant();
        switch (s)
        {
            case "сегодня" or "today": return Today;
            case "вчера" or "yesterday": return Today.AddDays(-1);
            case "позавчера": return Today.AddDays(-2);
            case "завтра" or "tomorrow": return Today.AddDays(1);
        }
        if (DateOnly.TryParseExact(s, ["yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        var m = ShortDate().Match(s);
        if (m.Success)
        {
            var day = int.Parse(m.Groups[1].Value);
            var month = int.Parse(m.Groups[2].Value);
            try
            {
                var candidate = new DateOnly(Today.Year, month, day);
                return candidate > Today.AddDays(31) ? candidate.AddYears(-1) : candidate;
            }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        return null;
    }

    public static DateOnly WeekStart(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    [GeneratedRegex(@"^(\d{1,2})\.(\d{1,2})$")]
    private static partial Regex ShortDate();
}
