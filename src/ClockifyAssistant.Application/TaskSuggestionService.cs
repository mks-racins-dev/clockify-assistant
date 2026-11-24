using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace ClockifyAssistant.Application;

/// <summary>
/// UC-10: proposes additional templates when the day is short. Suggestions never count until the user confirms
/// they were actually done. Never pads the day beyond the deficit.
/// </summary>
public sealed class TaskSuggestionService(IAppDbContext db, TimeContext time, ProjectResolver resolver)
{
    public async Task<List<WorkEntry>> SuggestAsync(WorkDay day, int deficitSeconds, CancellationToken ct)
    {
        var added = new List<WorkEntry>();
        if (deficitSeconds <= 0) return added;

        var templates = await db.Templates.AsNoTracking()
            .Where(t => t.Active && t.Kind == TemplateKind.Additional && t.TriggerKeyword == null)
            .OrderBy(t => t.Id).ToListAsync(ct);

        var historyFrom = day.Date.AddDays(-30);
        var history = await db.WorkEntries.AsNoTracking()
            .Where(e => e.OccurrenceKey != null && e.WorkDay!.Date >= historyFrom && e.WorkDay.Date < day.Date &&
                        (e.Status == EntryStatus.Confirmed || e.Status == EntryStatus.Synced))
            .Select(e => new { e.OccurrenceKey, e.WorkDay!.Date })
            .ToListAsync(ct);

        // "Любой клиент" templates go to the client with the most user-reported work today.
        var busiestClient = day.Entries
            .Where(e => e.IsActive && e.Source is EntrySource.UserText or EntrySource.UserVoice && e.RawClient is not null)
            .GroupBy(e => e.RawClient!).OrderByDescending(g => g.Sum(e => e.DurationSeconds ?? 0)).Select(g => g.Key).FirstOrDefault();

        var remaining = deficitSeconds;
        foreach (var t in templates)
        {
            var client = t.ClientName == "*" ? busiestClient : t.ClientName;
            if (client is null) continue;
            var key = $"{t.Id}:{client}";
            if (day.Entries.Any(e => e.OccurrenceKey == key)) continue; // already present, suggested or rejected today
            if (t.MinDaysBetween > 0 && history.Any(h => h.OccurrenceKey == key && h.Date > day.Date.AddDays(-t.MinDaysBetween))) continue;

            var project = await resolver.FindExactAsync(client, t.ProjectName, ct);
            if (project is null) continue;
            if (day.Entries.Any(e => e.IsActive && e.ProjectId == project.Id && WorkEntryService.SameTask(e.Description, t.Description))) continue;

            var minutes = t.DefaultMinutes;
            if (t.MaxMinutes is { } max && t.MinMinutes is { } min) minutes = Math.Clamp(remaining / 60, min, max);
            if (minutes * 60 > remaining && added.Count > 0) continue;

            var entry = new WorkEntry
            {
                ProjectId = project.Id, RawClient = client, TemplateId = t.Id, OccurrenceKey = key,
                Description = TextNormalizer.Description(t.Description), DurationSeconds = minutes * 60,
                Source = EntrySource.AdditionalTemplate, DurationSource = DurationSource.TemplateEstimate,
                Status = EntryStatus.Suggested, CreatedUtc = time.NowUtc, UpdatedUtc = time.NowUtc,
            };
            day.Entries.Add(entry);
            added.Add(entry);
            remaining -= minutes * 60;
            if (remaining <= 0 || added.Count >= 5) break;
        }
        return added;
    }
}
