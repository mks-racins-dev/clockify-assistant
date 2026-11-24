using System.Text;
using System.Text.Json;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

public sealed class WeeklySummaryService(IAppDbContext db, WorkDayService days)
{
    /// <summary>UC-21: totals by day, client and project; unclosed days listed separately.</summary>
    public async Task<string> BuildAsync(DateOnly anyDayOfWeek, CancellationToken ct)
    {
        var start = TimeContext.WeekStart(anyDayOfWeek);
        var end = start.AddDays(6);
        var list = await db.WorkDays.AsNoTracking().Include(d => d.Entries).ThenInclude(e => e.Project)
            .Where(d => d.Date >= start && d.Date <= end).OrderBy(d => d.Date).ToListAsync(ct);

        var sb = new StringBuilder($"📊 Неделя {start:dd.MM}–{end:dd.MM}\n\nПо дням:\n");
        int total = 0, target = 0;
        var unclosed = new List<string>();
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            var rule = await days.GetRuleAsync(d, ct);
            var day = list.FirstOrDefault(x => x.Date == d);
            var secs = day?.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0) ?? 0;
            if (!rule.IsWorking && secs == 0) continue;
            var t = day?.TargetMinutes * 60 ?? rule.TargetMinutes * 60;
            total += secs;
            target += t;
            var st = day is null ? "нет данных" : TimesheetGenerator.StatusText(day.Status);
            sb.AppendLine($"{TimesheetGenerator.Ru(d.DayOfWeek)} {d:dd.MM}: {TextNormalizer.FormatMinutes(secs)} / {TextNormalizer.FormatMinutes(t)} · {st}");
            if (day?.Status != WorkDayStatus.Synced && rule.IsWorking) unclosed.Add($"{d:dd.MM} ({st})");
        }

        var entries = list.SelectMany(d => d.Entries).Where(e => e.CountsTowardsTotal).ToList();
        sb.AppendLine("\nПо клиентам:");
        foreach (var g in entries.GroupBy(e => e.Project?.ClientName ?? e.RawClient ?? "без клиента").OrderByDescending(g => g.Sum(e => e.DurationSeconds ?? 0)))
            sb.AppendLine($"• {g.Key}: {TextNormalizer.FormatMinutes(g.Sum(e => e.DurationSeconds ?? 0))}");
        sb.AppendLine("\nПо проектам:");
        foreach (var g in entries.GroupBy(e => e.Project?.DisplayName ?? "без проекта").OrderByDescending(g => g.Sum(e => e.DurationSeconds ?? 0)))
            sb.AppendLine($"• {g.Key}: {TextNormalizer.FormatMinutes(g.Sum(e => e.DurationSeconds ?? 0))}");

        sb.AppendLine($"\nИтого: {TextNormalizer.FormatMinutes(total)} из {TextNormalizer.FormatMinutes(target)}");
        if (unclosed.Count > 0) sb.AppendLine("\n⚠️ Незакрытые дни: " + string.Join(", ", unclosed));
        return sb.ToString();
    }
}

public sealed class WorkingCalendarService(IAppDbContext db, TimeContext time)
{
    public async Task<string> SetAsync(DateOnly from, DateOnly to, DayKind kind, string? reason, CancellationToken ct)
    {
        if (to < from) (from, to) = (to, from);
        if ((to.DayNumber - from.DayNumber) > 60) return "Слишком длинный период (максимум 60 дней).";
        db.CalendarExceptions.Add(new CalendarException { From = from, To = to, Kind = kind, Reason = reason });

        // Days already created get their target recalculated; recurring drafts are removed for non-working days.
        var affected = await db.WorkDays.Include(d => d.Entries).Where(d => d.Date >= from && d.Date <= to).ToListAsync(ct);
        foreach (var d in affected)
        {
            if (kind is DayKind.Workday or DayKind.WeekendWork) continue;
            d.TargetMinutes = 0;
            foreach (var e in d.Entries.Where(e => e.Source is EntrySource.DailyTemplate or EntrySource.WeeklyTemplate && e.ExternalId is null))
                e.Status = EntryStatus.Cancelled;
            d.MarkChanged();
        }
        await db.SaveChangesAsync(ct);
        var what = kind switch
        {
            DayKind.Vacation => "отпуск", DayKind.SickLeave => "больничный", DayKind.WeekendWork => "рабочий день (выходной)",
            DayKind.Holiday => "праздник", DayKind.Workday => "рабочий день", _ => "выходной",
        };
        return from == to ? $"{from:dd.MM.yyyy}: {what}." : $"{from:dd.MM}–{to:dd.MM.yyyy}: {what}.";
    }
}

public sealed record TemplateChange(string Action, int? TemplateId, int? Minutes, TaskTemplate? NewTemplate);

/// <summary>UC-20: template changes are staged as PendingAction and applied only after a confirm button.</summary>
public sealed class RecurringTaskService(IAppDbContext db, TimeContext time)
{
    public async Task<string> ListAsync(CancellationToken ct)
    {
        var list = await db.Templates.AsNoTracking().OrderBy(t => t.Kind).ThenBy(t => t.Id).ToListAsync(ct);
        var sb = new StringBuilder("📋 Шаблоны\n");
        foreach (var g in list.GroupBy(t => t.Kind))
        {
            sb.AppendLine().AppendLine(g.Key switch { TemplateKind.Daily => "Ежедневные:", TemplateKind.Weekly => "Еженедельные:", _ => "Дополнительные:" });
            foreach (var t in g)
            {
                var days = t.Kind == TemplateKind.Weekly ? $" [{DaysText(t.Days)}]" : "";
                var range = t.MinMinutes is not null && t.MaxMinutes is not null ? $" ({t.MinMinutes}–{t.MaxMinutes})" : "";
                var trig = t.TriggerKeyword is not null ? $" ⇐ «{t.TriggerKeyword}»" : "";
                sb.AppendLine($"#{t.Id}{(t.Active ? "" : " ⏸")} {(t.ClientName == "*" ? "любой клиент" : t.ClientName)} / {t.ProjectName} — {t.Description} — {t.DefaultMinutes} мин{range}{days}{trig}");
            }
        }
        sb.AppendLine("\nКоманды: /template_set ID минуты · /template_off ID · /template_on ID\n/template_add daily|weekly:пн,ср|additional; Клиент; Проект; описание; минуты");
        return sb.ToString();
    }

    public async Task<BotReply> StageAsync(TemplateChange change, CancellationToken ct)
    {
        string preview;
        if (change.NewTemplate is { } nt)
            preview = $"Добавить шаблон: {nt.Kind} {nt.ClientName} / {nt.ProjectName} — {nt.Description} — {nt.DefaultMinutes} мин";
        else
        {
            var t = await db.Templates.FirstOrDefaultAsync(x => x.Id == change.TemplateId, ct);
            if (t is null) return "Шаблон не найден.";
            preview = change.Action switch
            {
                "set" => $"Изменить #{t.Id} «{t.Description}» ({t.ClientName}): {t.DefaultMinutes} → {change.Minutes} мин",
                "off" => $"Отключить #{t.Id} «{t.Description}» ({t.ClientName})",
                _ => $"Включить #{t.Id} «{t.Description}» ({t.ClientName})",
            };
        }
        var pa = new PendingAction { Kind = "template", Payload = JsonSerializer.Serialize(change), CreatedUtc = time.NowUtc };
        db.PendingActions.Add(pa);
        await db.SaveChangesAsync(ct);
        return new BotReply(preview + "\nПодтвердить?", [[new Button("✅ Подтвердить", $"pa:{pa.Id}"), new Button("✖ Отмена", $"pc:{pa.Id}")]]);
    }

    public async Task<string> ApplyAsync(int pendingId, bool confirm, CancellationToken ct)
    {
        var pa = await db.PendingActions.FirstOrDefaultAsync(p => p.Id == pendingId && !p.Consumed, ct);
        if (pa is null) return "Действие уже обработано.";
        pa.Consumed = true;
        if (!confirm) { await db.SaveChangesAsync(ct); return "Отменено."; }
        if (pa.CreatedUtc < time.NowUtc.AddHours(-24)) { await db.SaveChangesAsync(ct); return "Срок подтверждения истёк."; }

        var change = JsonSerializer.Deserialize<TemplateChange>(pa.Payload)!;
        if (change.NewTemplate is { } nt)
        {
            nt.Id = 0;
            nt.ValidFrom = time.Today.AddDays(1); // never alters today's already-applied set silently
            db.Templates.Add(nt);
        }
        else
        {
            var t = await db.Templates.FirstAsync(x => x.Id == change.TemplateId, ct);
            switch (change.Action)
            {
                case "set": t.DefaultMinutes = change.Minutes!.Value; break;
                case "off": t.Active = false; break;
                default: t.Active = true; break;
            }
        }
        await db.SaveChangesAsync(ct);
        return "Шаблоны обновлены. Изменения действуют для новых дней.";
    }

    public static string DaysText(WeekDays d) => string.Join(",",
        new[] { (WeekDays.Monday, "пн"), (WeekDays.Tuesday, "вт"), (WeekDays.Wednesday, "ср"), (WeekDays.Thursday, "чт"),
                (WeekDays.Friday, "пт"), (WeekDays.Saturday, "сб"), (WeekDays.Sunday, "вс") }
            .Where(x => (d & x.Item1) != 0).Select(x => x.Item2));

    public static WeekDays ParseDays(string s)
    {
        var map = new Dictionary<string, WeekDays>
        {
            ["пн"] = WeekDays.Monday, ["вт"] = WeekDays.Tuesday, ["ср"] = WeekDays.Wednesday, ["чт"] = WeekDays.Thursday,
            ["пт"] = WeekDays.Friday, ["сб"] = WeekDays.Saturday, ["вс"] = WeekDays.Sunday,
        };
        var r = WeekDays.None;
        foreach (var p in s.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (map.TryGetValue(p, out var f)) r |= f;
        return r;
    }
}

/// <summary>Scheduled notifications. Each one has a unique key so it is delivered at most once (UC-26).</summary>
public sealed class NotificationService(
    IAppDbContext db, TimeContext time, WorkDayService days, TimesheetGenerator generator, WeeklySummaryService weekly,
    ClockifyCatalogService catalog, INotifier notifier, ILogger<NotificationService> log)
{
    private async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        // Until the user has written /start the chat is unknown: do not mark anything as delivered.
        if ((await catalog.GetSettingsAsync(ct)).TelegramChatId is null) return false;
        if (await db.Notifications.AnyAsync(n => n.Key == key, ct)) return false;
        db.Notifications.Add(new NotificationLog { Key = key, SentUtc = time.NowUtc });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    public async Task InitializeDayAsync(DateOnly date, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        if (!rule.IsWorking) return;
        var day = await days.EnsureDayAsync(date, ct);
        if (!await TryClaimAsync($"init:{date:yyyyMMdd}", ct)) return;
        var baseline = day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0);
        await notifier.SendAsync($"☀️ {date:dd.MM}: добавлены регулярные задачи ({TextNormalizer.FormatMinutes(baseline)}, оценка). " +
                                 "Пишите или надиктовывайте, что делаете в течение дня.", ct);
    }

    public async Task SendDailySummaryAsync(DateOnly date, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        if (!rule.IsWorking) return;
        if (await db.Notifications.AnyAsync(n => n.Key == $"summary:{date:yyyyMMdd}", ct)) return;
        var result = await generator.GenerateAsync(date, createRevision: true, ct);
        if (!await TryClaimAsync($"summary:{date:yyyyMMdd}", ct)) return;
        long? msgId = null;
        foreach (var m in result.Messages) msgId = await notifier.SendAsync(m, ct);
        if (result.Revision is not null && msgId is not null)
        {
            result.Revision.TelegramMessageId = msgId;
            await db.SaveChangesAsync(ct);
        }
        log.LogInformation("Сводка за {Date} отправлена", date);
    }

    public async Task SendReminderAsync(DateOnly date, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        if (!rule.IsWorking) return;
        var day = await days.LoadAsync(date, ct);
        if (day is null || day.Status is WorkDayStatus.Synced or WorkDayStatus.Approved or WorkDayStatus.Syncing) return;
        if (!await TryClaimAsync($"reminder:{date:yyyyMMdd}", ct)) return;
        await notifier.SendAsync(new BotReply(
            $"⏰ Сводка за {date:dd.MM} не утверждена. Черновик сохранён локально, в Clockify ничего не отправлено.",
            [[new Button("Показать сводку", $"rf:{date:yyyyMMdd}")]]), ct);
    }

    public async Task SendWeeklyAsync(DateOnly date, CancellationToken ct)
    {
        if (!await TryClaimAsync($"week:{TimeContext.WeekStart(date):yyyyMMdd}", ct)) return;
        await notifier.SendAsync(await weekly.BuildAsync(date, ct), ct);
    }

    /// <summary>UC-26: after a restart, deliver whatever was missed today (never twice).</summary>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        var settings = await catalog.GetSettingsAsync(ct);
        var now = TimeOnly.FromDateTime(time.NowLocal);
        var today = time.Today;
        if (now >= settings.WorkStart) await InitializeDayAsync(today, ct);
        if (now >= settings.SummaryTime) await SendDailySummaryAsync(today, ct);
        if (now >= settings.ReminderTime) await SendReminderAsync(today, ct);
        if (today.DayOfWeek == DayOfWeek.Friday && now >= settings.ReminderTime) await SendWeeklyAsync(today, ct);
    }
}
