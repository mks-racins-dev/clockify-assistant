using System.Text;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

public sealed record SummaryResult(WorkDay? Day, TimesheetRevision? Revision, IReadOnlyList<BotReply> Messages);

public sealed class TimesheetGenerator(
    IAppDbContext db, TimeContext time, WorkDayService days, ClockifyCatalogService catalog,
    TaskSuggestionService suggestions)
{
    /// <summary>
    /// By design the bot does not read what is already in Clockify: the day is filled as if it were empty.
    /// Entries imported by an older version are hidden so they don't affect totals.
    /// </summary>
    private async Task HideImportedAsync(WorkDay day, CancellationToken ct)
    {
        var imported = day.Entries.Where(e => e.IsManualClockify && e.Status != EntryStatus.Cancelled).ToList();
        if (imported.Count == 0) return;
        foreach (var e in imported) e.Status = EntryStatus.Cancelled;
        await db.SaveChangesAsync(ct);
    }

    public async Task<SummaryResult> GenerateAsync(DateOnly date, bool createRevision, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        var day = await days.EnsureDayAsync(date, ct);
        await db.WorkEntries.Where(e => e.WorkDayId == day.Id).Include(e => e.Template).Include(e => e.Project).LoadAsync(ct);

        var warnings = new List<string>();
        await HideImportedAsync(day, ct);

        // Short of 8 hours → propose tasks from the "in passing" list (counted only after the user confirms each).
        var deficit = day.TargetMinutes * 60 - day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0);
        if (createRevision && deficit > 0 && rule.IsWorking && day.Status is not (WorkDayStatus.Approved or WorkDayStatus.Syncing))
        {
            var pending = day.Entries.Where(e => e.Status == EntryStatus.Suggested).Sum(e => e.DurationSeconds ?? 0);
            if (await suggestions.SuggestAsync(day, deficit - pending, ct) is { Count: > 0 })
            {
                await db.SaveChangesAsync(ct);
                await db.WorkEntries.Where(e => e.WorkDayId == day.Id).Include(e => e.Project).LoadAsync(ct);
            }
        }

        if (day.Status is WorkDayStatus.Approved or WorkDayStatus.Syncing)
        {
            return new(day, null, Format(day, rule, null, null, warnings, "Идёт запись в Clockify, изменения будут доступны после завершения."));
        }

        var snapshot = await BuildSnapshotAsync(day, warnings, ct);
        var blockers = Blockers(day, snapshot);
        var hasChanges = snapshot.Any(s => s.Operation is not null);

        TimesheetRevision? revision = null;
        if (createRevision && hasChanges)
        {
            revision = await CreateRevisionAsync(day, snapshot, ct);
        }
        else if (!hasChanges && day.Status == WorkDayStatus.RevisionRequired)
        {
            day.Status = WorkDayStatus.Synced; // nothing left to change
            await db.SaveChangesAsync(ct);
        }

        string? footer = null;
        if (!hasChanges) footer = day.Entries.Any(e => e.Status == EntryStatus.Synced && !e.IsManualClockify)
            ? "Все изменения уже записаны в Clockify." : "Нет записей для отправки.";
        return new(day, revision, Format(day, rule, revision, snapshot, warnings, footer, blockers));
    }

    private async Task<TimesheetRevision> CreateRevisionAsync(WorkDay day, List<TimesheetRevisionEntry> snapshot, CancellationToken ct)
    {
        var stale = await db.Revisions.Where(r => r.WorkDayId == day.Id && r.Status == RevisionStatus.AwaitingApproval).ToListAsync(ct);
        foreach (var r in stale) r.Status = RevisionStatus.Superseded; // UC-15: old approve buttons stop working

        day.CurrentVersion += 1;
        var revision = new TimesheetRevision
        {
            WorkDayId = day.Id, Version = day.CurrentVersion, Status = RevisionStatus.AwaitingApproval,
            CreatedUtc = time.NowUtc, Entries = snapshot, PayloadHash = PayloadHasher.Hash(snapshot),
        };
        db.Revisions.Add(revision);
        if (day.Status != WorkDayStatus.AwaitingApproval) day.TransitionTo(WorkDayStatus.AwaitingApproval);
        await db.SaveChangesAsync(ct);
        return revision;
    }

    /// <summary>Builds the immutable snapshot: reconstructed intervals and the Clockify operation each entry needs.</summary>
    private async Task<List<TimesheetRevisionEntry>> BuildSnapshotAsync(WorkDay day, List<string> warnings, CancellationToken ct)
    {
        var settings = await catalog.GetSettingsAsync(ct);
        var windowStart = time.ToUtc(day.Date, settings.WorkStart);
        var windowEnd = time.ToUtc(day.Date, settings.WorkEnd);

        var approvedIds = await db.Revisions.AsNoTracking()
            .Where(r => r.WorkDayId == day.Id && r.Status == RevisionStatus.Approved).Select(r => r.Id).ToListAsync(ct);
        var approvedEntries = await db.RevisionEntries.AsNoTracking().Where(re => approvedIds.Contains(re.RevisionId)).ToListAsync(ct);
        var approvedById = approvedEntries.GroupBy(x => x.WorkEntryId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.RevisionId).First());

        var busy = new List<Interval>();
        foreach (var e in day.Entries.Where(e => e.IsActive && e.IsManualClockify && e.StartUtc is not null))
            busy.Add(new Interval(e.StartUtc!.Value, e.EndUtc ?? time.NowUtc));

        var countable = day.Entries.Where(e => e.CountsTowardsTotal && !e.IsManualClockify && e.DurationSeconds > 0 && e.ProjectId is not null).ToList();
        foreach (var e in countable.Where(e => e.ExternalId is not null && e.StartUtc is not null))
            busy.Add(new Interval(e.StartUtc!.Value, e.StartUtc.Value.AddSeconds(WithSeconds(e.Id, e.DurationSeconds!.Value))));

        var requests = countable.Where(e => e.ExternalId is null)
            .Select(e => new AllocationRequest(e.Id, WithSeconds(e.Id, e.DurationSeconds!.Value),
                e.Template?.FixedStart is { } fs ? time.ToUtc(day.Date, fs) : null))
            .ToList();
        var allocation = TimeAllocator.Allocate(windowStart, windowEnd, busy, requests);
        if (allocation.Values.Any(iv => iv.End > windowEnd))
            warnings.Add($"Часть записей выходит за {settings.WorkEnd:HH\\:mm} — время восстановлено условно.");

        var visible = WorkDayService.Visible(day);
        var list = new List<TimesheetRevisionEntry>();
        foreach (var e in visible.Where(e => e.CountsTowardsTotal || e.IsManualClockify))
        {
            if (e.IsRunning) continue;
            DateTime start, end;
            if (allocation.TryGetValue(e.Id, out var iv)) (start, end) = (iv.Start, iv.End);
            else if (e.StartUtc is not null) (start, end) = (e.StartUtc.Value, e.EndUtc ?? e.StartUtc.Value.AddSeconds(e.DurationSeconds ?? 0));
            else continue;
            if (!e.IsManualClockify && e.ExternalId is not null) end = start.AddSeconds(WithSeconds(e.Id, e.DurationSeconds ?? 0));

            if (!e.IsManualClockify) { e.StartUtc = start; e.EndUtc = end; }

            SyncOperationType? op = null;
            if (!e.IsManualClockify && e.ProjectId is not null)
            {
                if (e.ExternalId is null) op = SyncOperationType.Create;
                else if (approvedById.TryGetValue(e.Id, out var prev) &&
                         (prev.ProjectExternalId != e.Project?.ExternalId || prev.Description != e.Description ||
                          prev.StartUtc != start || prev.EndUtc != end)) op = SyncOperationType.Update;
            }

            list.Add(new TimesheetRevisionEntry
            {
                WorkEntryId = e.Id, Number = visible.IndexOf(e) + 1,
                ProjectExternalId = e.Project?.ExternalId, ProjectDisplay = e.Project?.DisplayName ?? e.RawClient ?? "без проекта",
                Description = e.Description, DurationSeconds = (int)(end - start).TotalSeconds,
                StartUtc = start, EndUtc = end, Billable = e.Project?.Billable ?? false,
                IsManualClockify = e.IsManualClockify, DurationSource = e.DurationSource, Operation = op,
                ExistingExternalId = e.IsManualClockify ? null : e.ExternalId,
            });
        }

        // Excluded entries that were already written to Clockify → Delete (UC-18/23).
        foreach (var e in day.Entries.Where(e => e.Status == EntryStatus.Cancelled && !e.IsManualClockify && e.ExternalId is not null))
        {
            list.Add(new TimesheetRevisionEntry
            {
                WorkEntryId = e.Id, Number = 0, ProjectExternalId = e.Project?.ExternalId,
                ProjectDisplay = e.Project?.DisplayName ?? "", Description = e.Description,
                StartUtc = e.StartUtc ?? windowStart, EndUtc = e.EndUtc ?? windowStart, DurationSeconds = 0,
                Operation = SyncOperationType.Delete, ExistingExternalId = e.ExternalId, DurationSource = e.DurationSource,
            });
        }
        await db.SaveChangesAsync(ct);
        return list;
    }

    /// <summary>
    /// Clockify entries carry seconds: whole-minute durations get 1–59 extra seconds,
    /// stable per entry (same value on every summary, so the version signature doesn't change).
    /// Durations the user gave with seconds are kept as is.
    /// </summary>
    public static int WithSeconds(int entryId, int durationSeconds) =>
        durationSeconds % 60 != 0 ? durationSeconds : durationSeconds + 1 + (int)((uint)(entryId * 2654435761u) % 59);

    public static List<string> Blockers(WorkDay day, IReadOnlyList<TimesheetRevisionEntry> snapshot)
    {
        var b = new List<string>();
        var unclear = day.Entries.Where(e => e.Status == EntryStatus.NeedsClarification).ToList();
        if (unclear.Count > 0) b.Add($"нужно уточнить записей: {unclear.Count}");
        if (day.Entries.Any(e => e.IsActive && e.Project is { Archived: true } && !e.IsManualClockify && e.Status != EntryStatus.Synced))
            b.Add("есть записи в архивных проектах");
        var placed = snapshot.Where(s => s.Operation != SyncOperationType.Delete).OrderBy(s => s.StartUtc).ToList();
        for (var i = 1; i < placed.Count; i++)
            if (placed[i].StartUtc < placed[i - 1].EndUtc && (placed[i].Operation is not null || placed[i - 1].Operation is not null))
            {
                b.Add($"пересечение интервалов: №{placed[i - 1].Number} и №{placed[i].Number}");
                break;
            }
        return b;
    }

    public List<BotReply> Format(
        WorkDay day, DayRule rule, TimesheetRevision? revision, List<TimesheetRevisionEntry>? snapshot,
        List<string> warnings, string? footer, List<string>? blockers = null)
    {
        var visible = WorkDayService.Visible(day).Where(e => e.Status != EntryStatus.Suggested).ToList();
        foreach (var old in visible.Where(e => e.IsManualClockify).ToList()) visible.Remove(old); // never shown (legacy imports)
        var sb = new StringBuilder();
        sb.AppendLine($"📅 {day.Date:dd.MM} ({Ru(day.Date.DayOfWeek)})");
        if (day.Status == WorkDayStatus.Synced) sb.AppendLine("✅ Записано в Clockify");
        if (!rule.IsWorking) sb.AppendLine($"Нерабочий день: {rule.Reason ?? "выходной"}");

        var mine = visible.Where(e => !e.IsManualClockify).ToList();
        if (mine.Count > 0)
        {
            sb.AppendLine();
            foreach (var e in mine) sb.AppendLine(Line(visible.IndexOf(e) + 1, e));
        }
        var manual = visible.Where(e => e.IsManualClockify && !e.IsRunning).ToList();
        if (manual.Count > 0)
        {
            sb.AppendLine().AppendLine("Уже есть в Clockify (вы внесли сами):");
            foreach (var e in manual) sb.AppendLine("• " + Line(0, e)[3..]);
        }

        var total = day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0);
        sb.AppendLine().AppendLine($"Итого: {TextNormalizer.FormatMinutes(total)} из {TextNormalizer.FormatMinutes(day.TargetMinutes * 60)}");

        var offered = WorkDayService.Visible(day).Where(e => e.Status == EntryStatus.Suggested).ToList();
        if (offered.Count > 0)
        {
            sb.AppendLine().AppendLine("💡 До 8 часов не хватает. Что из этого вы делали? Отметьте кнопками:");
            foreach (var (e, i) in offered.Select((e, i) => (e, i))) sb.AppendLine($"{(char)('А' + i)}. " + Line(0, e)[3..]);
        }

        if (rule.IsWorking && !day.Entries.Any(e => e.IsActive && e.Source is EntrySource.UserText or EntrySource.UserVoice))
            sb.AppendLine("Вы ещё не писали, что делали сегодня — напишите или надиктуйте.");
        foreach (var w in warnings) sb.AppendLine("⚠️ " + w);
        if (blockers is { Count: > 0 }) sb.AppendLine("Чтобы утвердить, уточните задачи с ❓.");
        if (footer is not null) sb.AppendLine(footer);

        var buttons = new List<IReadOnlyList<Button>>();
        foreach (var (e, i) in offered.Select((e, i) => (e, i)))
            buttons.Add([new Button($"✅ {(char)('А' + i)} делала", $"sg:{e.Id}"), new Button($"✖ {(char)('А' + i)} нет", $"sx:{e.Id}")]);
        foreach (var c in visible.Where(e => e.Status == EntryStatus.NeedsClarification).Take(8))
            buttons.Add([new Button($"❓ Уточнить №{visible.IndexOf(c) + 1}", $"cl:{c.Id}")]);
        if (mine.Count > 0 && day.Status is not (WorkDayStatus.Approved or WorkDayStatus.Syncing))
            buttons.Add([new Button("✏️ Изменить время", $"ed:{day.Id}"), new Button("🚫 Убрать", $"xl:{day.Id}")]);
        if (revision is not null && blockers is not { Count: > 0 })
            buttons.Add([new Button("✅ Утвердить и записать в Clockify", $"ap:{revision.Id}:{revision.PayloadHash[..8]}")]);

        return Paginate(sb.ToString(), buttons.Count > 0 ? buttons : null);
    }

    private static string Line(int n, WorkEntry e)
    {
        var who = e.Project?.ClientName ?? e.Project?.Name ?? e.RawClient ?? "?";
        var dur = e.DurationSeconds is > 0 ? TextNormalizer.FormatMinutes(e.DurationSeconds.Value) : "время?";
        var mark = e.Status == EntryStatus.NeedsClarification ? " ❓" : e.Status == EntryStatus.Synced && !e.IsManualClockify ? " ✔" : "";
        return $"{n}. {who} — {e.Description} — {dur}{mark}";
    }

    public static List<BotReply> Paginate(string text, IReadOnlyList<IReadOnlyList<Button>>? buttons, int limit = 3800)
    {
        var pages = new List<string>();
        var current = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (current.Length + line.Length + 1 > limit && current.Length > 0)
            {
                pages.Add(current.ToString());
                current.Clear();
            }
            current.Append(line).Append('\n');
        }
        if (current.Length > 0) pages.Add(current.ToString());
        return pages.Select((p, i) => new BotReply(
            pages.Count > 1 ? $"({i + 1}/{pages.Count})\n{p.TrimEnd()}" : p.TrimEnd(),
            i == pages.Count - 1 ? buttons : null)).ToList();
    }

    public static string StatusText(WorkDayStatus s) => s switch
    {
        WorkDayStatus.Draft => "черновик",
        WorkDayStatus.AwaitingApproval => "ждёт утверждения",
        WorkDayStatus.Approved => "утверждено",
        WorkDayStatus.Syncing => "запись в Clockify",
        WorkDayStatus.Synced => "записано в Clockify",
        WorkDayStatus.PartiallySynced => "записано частично",
        WorkDayStatus.SyncFailed => "ошибка записи",
        WorkDayStatus.RevisionRequired => "есть изменения после записи",
        _ => s.ToString(),
    };

    private static string OpText(SyncOperationType t) => t switch
    {
        SyncOperationType.Create => "создать",
        SyncOperationType.Update => "изменить",
        _ => "удалить",
    };

    public static string Ru(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "пн", DayOfWeek.Tuesday => "вт", DayOfWeek.Wednesday => "ср", DayOfWeek.Thursday => "чт",
        DayOfWeek.Friday => "пт", DayOfWeek.Saturday => "сб", _ => "вс",
    };
}
