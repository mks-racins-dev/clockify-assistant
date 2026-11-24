using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace ClockifyAssistant.Application;

public sealed record AddTaskInput(
    DateOnly Date, string? Client, string? Project, string Description, int? DurationMinutes, bool Estimated, EntrySource Source);

public sealed record AddTaskOutcome(WorkEntry Entry, bool UpdatedExisting, ResolveResult Resolution, WorkEntry? DependencySuggestion);

public sealed class WorkEntryService(IAppDbContext db, TimeContext time, WorkDayService days, ProjectResolver resolver)
{
    public async Task<AddTaskOutcome> AddAsync(AddTaskInput input, CancellationToken ct)
    {
        var day = await days.EnsureDayAsync(input.Date, ct);
        var resolution = await resolver.ResolveAsync(input.Client, input.Project, ct);
        var description = TextNormalizer.Description(input.Description);
        var now = time.NowUtc;

        // Template estimate when duration is missing (UC-04).
        int? minutes = input.DurationMinutes is > 0 ? input.DurationMinutes : null;
        var durationSource = minutes is null ? DurationSource.Unknown : DurationSource.UserEstimate;
        TaskTemplate? template = null;
        if (resolution.Project is not null)
        {
            template = await FindTemplateAsync(resolution.Project, description, ct);
            if (minutes is null && template is not null)
            {
                minutes = template.DefaultMinutes;
                durationSource = DurationSource.TemplateEstimate;
            }
        }

        // Do not duplicate an existing entry (template occurrence or same task) — update it instead (UC-02).
        var existing = resolution.Project is null ? null : day.Entries.FirstOrDefault(e =>
            e.IsActive && !e.IsManualClockify && e.ProjectId == resolution.Project.Id &&
            (SameTask(e.Description, description) || (template is not null && e.TemplateId == template.Id)));

        var entry = existing ?? new WorkEntry { CreatedUtc = now, Source = input.Source, Description = description };
        if (existing is null) day.Entries.Add(entry);
        else if (existing.Status == EntryStatus.Suggested) existing.Status = EntryStatus.Confirmed;

        entry.ProjectId = resolution.Project?.Id ?? entry.ProjectId;
        entry.RawClient = resolution.ClientName ?? input.Client;
        if (existing is null || existing.TemplateId is null) entry.Description = description;
        entry.TemplateId ??= template?.Id;
        if (minutes is not null)
        {
            entry.DurationSeconds = minutes.Value * 60;
            entry.DurationSource = durationSource;
        }
        else if (existing is null)
        {
            entry.DurationSource = DurationSource.Unknown;
        }
        entry.UpdatedUtc = now;
        RefreshStatus(entry, resolution);
        day.MarkChanged();

        WorkEntry? suggestion = null;
        if (entry.ProjectId is not null) suggestion = await ApplyDependencyRulesAsync(day, entry, ct);

        await db.SaveChangesAsync(ct);
        return new(entry, existing is not null, resolution, suggestion);
    }

    private static void RefreshStatus(WorkEntry entry, ResolveResult? resolution)
    {
        if (entry.ProjectId is null)
        {
            entry.Status = EntryStatus.NeedsClarification;
            entry.ClarificationNote = resolution?.Problem ?? "уточните проект";
        }
        else if (entry.DurationSeconds is null or <= 0)
        {
            entry.Status = EntryStatus.NeedsClarification;
            entry.ClarificationNote = "укажите продолжительность";
        }
        else
        {
            if (entry.Status is EntryStatus.NeedsClarification or EntryStatus.Draft or EntryStatus.Failed) entry.Status = EntryStatus.Confirmed;
            if (entry.Status is EntryStatus.Synced) entry.Status = EntryStatus.Confirmed; // changed after sync → will be updated by a revision
            entry.ClarificationNote = null;
        }
    }

    public static bool SameTask(string a, string b)
    {
        var ka = TextNormalizer.Key(a);
        var kb = TextNormalizer.Key(b);
        if (ka.Length == 0 || kb.Length == 0) return false;
        return ka == kb || (Math.Min(ka.Length, kb.Length) >= 6 && (ka.Contains(kb) || kb.Contains(ka)));
    }

    private async Task<TaskTemplate?> FindTemplateAsync(CatalogProject project, string description, CancellationToken ct)
    {
        var templates = await db.Templates.AsNoTracking().Where(t => t.Active).ToListAsync(ct);
        return templates.FirstOrDefault(t =>
            (t.ClientName == "*" || TextNormalizer.Key(t.ClientName) == TextNormalizer.Key(project.ClientName ?? "")) &&
            TextNormalizer.Key(t.ProjectName) == TextNormalizer.Key(project.Name) &&
            (SameTask(t.Description, description) || KeywordOverlap(t.Description, description)));
    }

    private static bool KeywordOverlap(string template, string text)
    {
        var words = template.ToLowerInvariant().Split([' ', '-', ','], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 5).ToList();
        var t = text.ToLowerInvariant();
        return words.Count > 0 && words.Count(w => t.Contains(w[..^1])) * 2 >= words.Count;
    }

    /// <summary>UC-09: launching a campaign suggests a placement check for the same client on the same day.</summary>
    private async Task<WorkEntry?> ApplyDependencyRulesAsync(WorkDay day, WorkEntry trigger, CancellationToken ct)
    {
        var rules = await db.Templates.AsNoTracking().Where(t => t.Active && t.TriggerKeyword != null).ToListAsync(ct);
        foreach (var rule in rules)
        {
            if (!trigger.Description.Contains(rule.TriggerKeyword!, StringComparison.OrdinalIgnoreCase)) continue;
            if (trigger.Description.Contains("плейсмент", StringComparison.OrdinalIgnoreCase)) continue; // already included
            var key = $"{rule.Id}:{trigger.RawClient}";
            if (day.Entries.Any(e => e.OccurrenceKey == key)) continue;
            if (day.Entries.Any(e => e.IsActive && e.ProjectId == trigger.ProjectId && SameTask(e.Description, rule.Description))) continue;

            var s = new WorkEntry
            {
                ProjectId = trigger.ProjectId, RawClient = trigger.RawClient, TemplateId = rule.Id, OccurrenceKey = key,
                Description = TextNormalizer.Description(rule.Description), DurationSeconds = rule.DefaultMinutes * 60,
                Source = EntrySource.DependencyRule, DurationSource = DurationSource.TemplateEstimate, Status = EntryStatus.Suggested,
                CreatedUtc = time.NowUtc, UpdatedUtc = time.NowUtc,
            };
            day.Entries.Add(s);
            return s;
        }
        return null;
    }

    public async Task<WorkEntry?> FindByNumberAsync(DateOnly date, int number, CancellationToken ct)
    {
        var day = await days.LoadAsync(date, ct);
        if (day is null) return null;
        var list = WorkDayService.Visible(day);
        return number >= 1 && number <= list.Count ? list[number - 1] : null;
    }

    public async Task<string> SetDurationAsync(int entryId, int minutes, CancellationToken ct)
    {
        if (minutes <= 0 || minutes > 16 * 60) return "Продолжительность должна быть от 1 минуты до 16 часов.";
        var (entry, day) = await LoadEntryAsync(entryId, ct);
        if (entry is null || day is null) return "Запись не найдена.";
        if (entry.IsManualClockify) return "Это ручная запись Clockify — она не изменяется ботом.";
        entry.DurationSeconds = minutes * 60;
        entry.DurationSource = DurationSource.UserEstimate;
        entry.UpdatedUtc = time.NowUtc;
        RefreshStatus(entry, null);
        day.MarkChanged();
        await db.SaveChangesAsync(ct);
        return $"Обновлено: {entry.Description} — {TextNormalizer.FormatMinutes(entry.DurationSeconds.Value)}.";
    }

    public async Task<string> SetDescriptionAsync(int entryId, string description, CancellationToken ct)
    {
        var (entry, day) = await LoadEntryAsync(entryId, ct);
        if (entry is null || day is null) return "Запись не найдена.";
        if (entry.IsManualClockify) return "Это ручная запись Clockify — она не изменяется ботом.";
        entry.Description = TextNormalizer.Description(description);
        entry.UpdatedUtc = time.NowUtc;
        RefreshStatus(entry, null);
        day.MarkChanged();
        await db.SaveChangesAsync(ct);
        return $"Описание обновлено: {entry.Description}.";
    }

    public async Task<string> SetProjectAsync(int entryId, int projectId, CancellationToken ct)
    {
        var (entry, day) = await LoadEntryAsync(entryId, ct);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && !p.Archived, ct);
        if (entry is null || day is null || project is null) return "Запись или проект не найдены.";
        entry.ProjectId = project.Id;
        entry.RawClient = project.ClientName;
        entry.UpdatedUtc = time.NowUtc;
        RefreshStatus(entry, null);
        day.MarkChanged();
        await db.SaveChangesAsync(ct);
        var tail = entry.Status == EntryStatus.NeedsClarification ? $" Осталось: {entry.ClarificationNote}." : "";
        return $"Проект: {project.DisplayName}.{tail}";
    }

    /// <summary>Excludes an entry. A synced entry becomes a Delete operation in the next approved revision.</summary>
    public async Task<string> ExcludeAsync(int entryId, CancellationToken ct)
    {
        var (entry, day) = await LoadEntryAsync(entryId, ct);
        if (entry is null || day is null) return "Запись не найдена.";
        if (entry.IsManualClockify) return "Ручные записи Clockify удаляйте в самом Clockify.";
        entry.Status = EntryStatus.Cancelled;
        entry.UpdatedUtc = time.NowUtc;
        day.MarkChanged();
        await db.SaveChangesAsync(ct);
        return entry.ExternalId is null
            ? $"Исключено: {entry.Description}."
            : $"Исключено: {entry.Description}. Запись будет удалена из Clockify после утверждения новой версии.";
    }

    public async Task<string> ConfirmSuggestionAsync(int entryId, bool accept, CancellationToken ct)
    {
        var (entry, day) = await LoadEntryAsync(entryId, ct);
        if (entry is null || day is null || entry.Status != EntryStatus.Suggested) return "Предложение уже обработано.";
        entry.Status = accept ? EntryStatus.Confirmed : EntryStatus.Cancelled;
        entry.UpdatedUtc = time.NowUtc;
        day.MarkChanged();
        await db.SaveChangesAsync(ct);
        return accept
            ? $"Подтверждено как выполненное: {entry.Description} ({TextNormalizer.FormatMinutes(entry.DurationSeconds ?? 0)}, оценка)."
            : $"Отклонено: {entry.Description}.";
    }

    private async Task<(WorkEntry?, WorkDay?)> LoadEntryAsync(int entryId, CancellationToken ct)
    {
        var entry = await db.WorkEntries.Include(e => e.WorkDay).FirstOrDefaultAsync(e => e.Id == entryId, ct);
        return (entry, entry?.WorkDay);
    }
}
