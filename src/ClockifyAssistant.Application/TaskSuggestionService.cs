using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace ClockifyAssistant.Application;

/// <summary>
/// When the day is short of the target, proposes tasks from the "in passing" list.
/// Suggestions never count and are never sent until the user marks them as actually done.
/// Never proposes more than the missing time.
/// </summary>
public sealed class TaskSuggestionService(IAppDbContext db, TimeContext time, ProjectResolver resolver)
{
    public async Task<List<WorkEntry>> SuggestAsync(WorkDay day, int deficitSeconds, CancellationToken ct)
    {
        var added = new List<WorkEntry>();
        if (deficitSeconds <= 0) return added;

        var templates = await db.Templates.AsNoTracking()
            .Where(t => t.Active && t.Kind == TemplateKind.Additional)
            .OrderBy(t => t.TriggerKeyword == null).ThenBy(t => t.Id).ToListAsync(ct);

        var userTasks = day.Entries
            .Where(e => e.IsActive && e.Source is EntrySource.UserText or EntrySource.UserVoice && e.RawClient is not null)
            .ToList();
        // "Любой клиент" templates go to the client with the most reported work today.
        var busiestClient = userTasks.GroupBy(e => e.RawClient!)
            .OrderByDescending(g => g.Sum(e => e.DurationSeconds ?? 0)).Select(g => g.Key).FirstOrDefault();

        var remaining = deficitSeconds;
        foreach (var t in templates)
        {
            IEnumerable<string?> clients = t.TriggerKeyword is not null
                // e.g. placement check: only for clients that had a campaign launch today
                ? userTasks.Where(e => e.Description.Contains(t.TriggerKeyword, StringComparison.OrdinalIgnoreCase) &&
                                       !e.Description.Contains("плейсмент", StringComparison.OrdinalIgnoreCase))
                           .Select(e => e.RawClient).Distinct()
                : [t.ClientName == "*" ? busiestClient : t.ClientName];

            foreach (var client in clients)
            {
                if (client is null || remaining <= 0) continue;
                var key = $"{t.Id}:{client}";
                if (day.Entries.Any(e => e.OccurrenceKey == key)) continue; // already suggested (or declined) today

                var project = await resolver.FindExactAsync(client, t.ProjectName, ct);
                if (project is null) continue;
                if (day.Entries.Any(e => e.IsActive && e.ProjectId == project.Id && WorkEntryService.SameTask(e.Description, t.Description))) continue;

                var minutes = t.MinMinutes is { } min && t.MaxMinutes is { } max ? Math.Clamp(remaining / 60, min, max) : t.DefaultMinutes;
                if (minutes * 60 > remaining + 10 * 60) continue; // don't overshoot the target noticeably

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
            }
            if (remaining <= 0) break;
        }
        return added;
    }
}
