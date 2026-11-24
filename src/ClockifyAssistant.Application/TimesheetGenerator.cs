using System.Text;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

public sealed record SummaryResult(WorkDay? Day, TimesheetRevision? Revision, IReadOnlyList<BotReply> Messages);

public sealed class TimesheetGenerator(
    IAppDbContext db, TimeContext time, WorkDayService days, ClockifyCatalogService catalog, IClockifyApi clockify,
    TaskSuggestionService suggestions, ILogger<TimesheetGenerator> log)
{
    /// <summary>UC-19/UC-25: imports manual Clockify entries and the running timer; never re-creates them.</summary>
    public async Task<string?> ImportRemoteAsync(WorkDay day, CancellationToken ct)
    {
        if (!clockify.IsConfigured) return "Clockify не настроен — ручные записи не загружены.";
        try
        {
            var (ws, user) = await catalog.EnsureIdentityAsync(ct);
            var (from, to) = time.DayRangeUtc(day.Date);
            var remote = await clockify.GetTimeEntriesAsync(ws, user, from, to, ct);
            var projects = await db.Projects.AsNoTracking().ToDictionaryAsync(p => p.ExternalId, p => p.Id, ct);
            var ours = day.Entries.Where(e => !e.IsManualClockify && e.ExternalId != null).Select(e => e.ExternalId!).ToHashSet();
            var pendingCreates = await db.Outbox.AsNoTracking()
                .Where(o => o.ExternalId != null).Select(o => o.ExternalId!).ToListAsync(ct);
            ours.UnionWith(pendingCreates);

            var imported = day.Entries.Where(e => e.IsManualClockify).ToList();
            var seen = new HashSet<string>();
            foreach (var r in remote)
            {
                if (ours.Contains(r.Id)) continue;
                seen.Add(r.Id);
                var e = imported.FirstOrDefault(x => x.ExternalId == r.Id);
                if (e is null)
                {
                    e = new WorkEntry { ExternalId = r.Id, Source = EntrySource.ClockifyImport, CreatedUtc = time.NowUtc };
                    day.Entries.Add(e);
                }
                var end = r.End;
                e.ProjectId = r.ProjectId is not null && projects.TryGetValue(r.ProjectId, out var pid) ? pid : null;
                e.Description = r.Description ?? "";
                e.StartUtc = r.Start;
                e.EndUtc = end;
                e.IsRunning = end is null;
                e.DurationSeconds = (int)((end ?? time.NowUtc) - r.Start).TotalSeconds;
                e.DurationSource = DurationSource.Measured;
                e.Status = EntryStatus.Synced;
                e.UpdatedUtc = time.NowUtc;
            }
            foreach (var e in imported.Where(e => !seen.Contains(e.ExternalId!))) e.Status = EntryStatus.Cancelled;
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is ClockifyApiException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Не удалось прочитать записи Clockify за {Date}", day.Date);
            return "Не удалось прочитать записи Clockify — ручные записи могут быть не учтены.";
        }
    }

    public async Task<SummaryResult> GenerateAsync(DateOnly date, bool createRevision, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        var day = await days.EnsureDayAsync(date, ct);
        await db.WorkEntries.Where(e => e.WorkDayId == day.Id).Include(e => e.Template).Include(e => e.Project).LoadAsync(ct);

        var warnings = new List<string>();
        if (await ImportRemoteAsync(day, ct) is { } w) warnings.Add(w);

        var totalSeconds = day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0);
        var deficit = day.TargetMinutes * 60 - totalSeconds;
        if (createRevision && deficit > 0 && rule.IsWorking)
        {
            await suggestions.SuggestAsync(day, deficit, ct);
            await db.SaveChangesAsync(ct);
            await db.WorkEntries.Where(e => e.WorkDayId == day.Id).Include(e => e.Project).LoadAsync(ct);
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
            busy.Add(new Interval(e.StartUtc!.Value, e.StartUtc.Value.AddSeconds(e.DurationSeconds!.Value)));

        var requests = countable.Where(e => e.ExternalId is null)
            .Select(e => new AllocationRequest(e.Id, e.DurationSeconds!.Value,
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
            if (!e.IsManualClockify && e.ExternalId is not null) end = start.AddSeconds(e.DurationSeconds ?? 0);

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
        var visible = WorkDayService.Visible(day);
        var snap = snapshot?.ToDictionary(s => s.WorkEntryId, s => s) ?? [];
        var sb = new StringBuilder();
        sb.AppendLine($"📅 {day.Date:dd.MM.yyyy} ({Ru(day.Date.DayOfWeek)})" + (revision is not null ? $" · версия {revision.Version}" : "") + $" · {StatusText(day.Status)}");
        if (!rule.IsWorking) sb.AppendLine($"Нерабочий день: {rule.Reason ?? rule.Kind.ToString()}");
        sb.AppendLine("Интервалы — восстановленное расписание, не фактические замеры.");

        void Section(string title, IEnumerable<WorkEntry> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            sb.AppendLine().AppendLine(title);
            foreach (var e in list) sb.AppendLine(Line(visible.IndexOf(e) + 1, e, snap.GetValueOrDefault(e.Id)));
        }

        Section("🔁 Регулярные (оценка по шаблону):", visible.Where(e => e.Source is EntrySource.DailyTemplate or EntrySource.WeeklyTemplate && e.Status != EntryStatus.NeedsClarification));
        Section("📝 Задачи:", visible.Where(e =>
            e.Source is EntrySource.UserText or EntrySource.UserVoice or EntrySource.AdditionalTemplate or EntrySource.DependencyRule &&
            e.Status is not (EntryStatus.Suggested or EntryStatus.NeedsClarification)));
        Section("⏱ Ручные записи Clockify:", visible.Where(e => e.IsManualClockify && !e.IsRunning));
        Section("▶️ Активный таймер (не учитывается):", visible.Where(e => e.IsRunning));
        Section("❓ Требуют уточнения:", visible.Where(e => e.Status == EntryStatus.NeedsClarification));
        Section("💡 Предложения (подтвердите, только если действительно выполнено):", visible.Where(e => e.Status == EntryStatus.Suggested));

        var total = day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0);
        var target = day.TargetMinutes * 60;
        sb.AppendLine().AppendLine($"Итого: {TextNormalizer.FormatMinutes(total)} из {TextNormalizer.FormatMinutes(target)}");
        if (total < target) sb.AppendLine($"Остаток: {TextNormalizer.FormatMinutes(target - total)}");
        else if (total > target) sb.AppendLine($"Превышение: {TextNormalizer.FormatMinutes(total - target)} (не сокращается автоматически)");

        if (!day.Entries.Any(e => e.IsActive && e.Source is EntrySource.UserText or EntrySource.UserVoice) && rule.IsWorking)
            sb.AppendLine().AppendLine("За день не было сообщений о задачах. Напишите или надиктуйте, что ещё было сделано.");

        if (snapshot is not null)
        {
            var ops = snapshot.Where(s => s.Operation is not null).GroupBy(s => s.Operation).Select(g => $"{OpText(g.Key!.Value)}: {g.Count()}").ToList();
            if (ops.Count > 0) sb.AppendLine().AppendLine("Будет отправлено в Clockify — " + string.Join(", ", ops));
        }
        foreach (var w in warnings) sb.AppendLine("⚠️ " + w);
        if (blockers is { Count: > 0 }) sb.AppendLine("⛔ Утверждение недоступно: " + string.Join("; ", blockers));
        if (footer is not null) sb.AppendLine().AppendLine(footer);

        var buttons = new List<IReadOnlyList<Button>>();
        foreach (var s in visible.Where(e => e.Status == EntryStatus.Suggested))
        {
            var n = visible.IndexOf(s) + 1;
            buttons.Add([new Button($"✅ №{n} выполнено", $"sg:{s.Id}"), new Button($"✖ №{n} не было", $"sx:{s.Id}")]);
        }
        foreach (var c in visible.Where(e => e.Status == EntryStatus.NeedsClarification).Take(5))
            buttons.Add([new Button($"❓ Уточнить №{visible.IndexOf(c) + 1}", $"cl:{c.Id}")]);
        buttons.Add([new Button("✏️ Изменить", $"ed:{day.Id}"), new Button("🚫 Исключить", $"xl:{day.Id}")]);
        var last = new List<Button> { new("🔄 Обновить сводку", $"rf:{day.Date:yyyyMMdd}") };
        if (revision is not null && blockers is not { Count: > 0 })
            last.Add(new Button("✅ Утвердить и записать", $"ap:{revision.Id}:{revision.PayloadHash[..8]}"));
        buttons.Add(last);

        return Paginate(sb.ToString(), buttons);
    }

    private string Line(int n, WorkEntry e, TimesheetRevisionEntry? s)
    {
        var who = e.Project?.DisplayName ?? e.RawClient ?? "?";
        var dur = e.DurationSeconds is > 0 ? TextNormalizer.FormatMinutes(e.DurationSeconds.Value) : "время?";
        var est = e.DurationSource switch
        {
            DurationSource.TemplateEstimate => " (оценка по шаблону)",
            DurationSource.UserEstimate => " (оценка)",
            _ => "",
        };
        var iv = s is not null ? $" · {time.ToLocal(s.StartUtc):HH:mm}–{time.ToLocal(s.EndUtc):HH:mm}"
               : e.IsRunning && e.StartUtc is not null ? $" · с {time.ToLocal(e.StartUtc.Value):HH:mm}" : "";
        var mark = e.Status == EntryStatus.Synced && !e.IsManualClockify ? " ✔" : e.Status == EntryStatus.Failed ? " ⚠" : "";
        var note = e.ClarificationNote is not null ? $" — {e.ClarificationNote}" : "";
        return $"{n}. {who} — {e.Description} — {dur}{est}{iv}{mark}{note}";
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
