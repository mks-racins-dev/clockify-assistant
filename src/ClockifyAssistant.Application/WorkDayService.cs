using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

public sealed class WorkDayService(
    IAppDbContext db, TimeContext time, ClockifyCatalogService catalog, ProjectResolver resolver, ILogger<WorkDayService> log)
{
    public async Task<DayRule> GetRuleAsync(DateOnly date, CancellationToken ct)
    {
        var settings = await catalog.GetSettingsAsync(ct);
        var exceptions = await db.CalendarExceptions.AsNoTracking().Where(e => e.From <= date && e.To >= date).ToListAsync(ct);
        return WorkingCalendar.Resolve(date, settings.TargetMinutes, exceptions);
    }

    /// <summary>Idempotently creates the WorkDay and adds the recurring templates as assumed entries (UC-08).</summary>
    public async Task<WorkDay> EnsureDayAsync(DateOnly date, CancellationToken ct)
    {
        var rule = await GetRuleAsync(date, ct);
        var day = await LoadAsync(date, ct);
        if (day is null)
        {
            day = new WorkDay { Date = date, TargetMinutes = rule.TargetMinutes };
            db.WorkDays.Add(day);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Created concurrently: unique (Date) index guarantees a single row.
                db.WorkDays.Entry(day).State = EntityState.Detached;
                day = await LoadAsync(date, ct) ?? throw new InvalidOperationException("WorkDay не найден после конфликта");
            }
        }
        else if (day.TargetMinutes != rule.TargetMinutes && day.Status is WorkDayStatus.Draft or WorkDayStatus.AwaitingApproval)
        {
            day.TargetMinutes = rule.TargetMinutes;
        }

        if (!day.TemplatesApplied && rule.IsWorking && rule.Kind != DayKind.WeekendWork)
        {
            await ApplyRecurringTemplatesAsync(day, ct);
            day.TemplatesApplied = true;
            await db.SaveChangesAsync(ct);
        }
        return day;
    }

    public Task<WorkDay?> LoadAsync(DateOnly date, CancellationToken ct) =>
        db.WorkDays.Include(d => d.Entries).ThenInclude(e => e.Project).FirstOrDefaultAsync(d => d.Date == date, ct);

    private async Task ApplyRecurringTemplatesAsync(WorkDay day, CancellationToken ct)
    {
        var templates = await db.Templates.Where(t => t.Active && t.Kind != TemplateKind.Additional).ToListAsync(ct);
        var now = time.NowUtc;
        foreach (var t in templates.Where(t => t.AppliesTo(day.Date)))
        {
            var key = $"{t.Id}:{t.ClientName}";
            if (day.Entries.Any(e => e.OccurrenceKey == key)) continue;
            var project = await resolver.FindExactAsync(t.ClientName, t.ProjectName, ct);
            day.Entries.Add(new WorkEntry
            {
                TemplateId = t.Id,
                OccurrenceKey = key,
                ProjectId = project?.Id,
                RawClient = t.ClientName,
                Description = TextNormalizer.Description(t.Description),
                DurationSeconds = t.DefaultMinutes * 60,
                Source = t.Kind == TemplateKind.Daily ? EntrySource.DailyTemplate : EntrySource.WeeklyTemplate,
                DurationSource = DurationSource.TemplateEstimate,
                Status = project is null ? EntryStatus.NeedsClarification : EntryStatus.AssumedRecurring,
                ClarificationNote = project is null ? $"проект {t.ClientName} / {t.ProjectName} не найден в Clockify" : null,
                StartUtc = t.FixedStart is { } fs ? time.ToUtc(day.Date, fs) : null,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }
        log.LogInformation("Шаблоны применены к {Date}", day.Date);
    }

    /// <summary>Entries shown to the user with stable numbering (manual Clockify records included).</summary>
    public static List<WorkEntry> Visible(WorkDay day) =>
        day.Entries.Where(e => e.IsActive && !e.IsManualClockify)
            .OrderBy(e => e.Status == EntryStatus.Suggested)
            .ThenBy(e => e.Id)
            .ToList();
}
