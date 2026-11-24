using System.Globalization;
using System.Text;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

public sealed record CallbackOutcome(string? Toast, IReadOnlyList<BotReply> Replies);

/// <summary>Routes commands, free text (via AI) and button callbacks to use cases. Text is data, never an approval.</summary>
public sealed class AssistantBot(
    IAppDbContext db, TimeContext time, IUserIntentParser parser, WorkDayService days, WorkEntryService entries,
    TimesheetGenerator generator, TimesheetApprovalService approval, ClockifySyncService sync, ClockifyCatalogService catalog,
    WeeklySummaryService weekly, WorkingCalendarService calendar, RecurringTaskService templates, IClockifyApi clockify,
    ILogger<AssistantBot> log)
{
    public const string Help = """
        Пишите или надиктовывайте, что сделали: «сегодня по полярис запускала рекламу полтора часа, по uniki отчет час».
        Бот ничего не записывает в Clockify без утверждения конкретной версии сводки кнопкой.

        /today — задачи за сегодня
        /yesterday — сводка за вчера
        /summary [дата] — сводка с кнопкой утверждения
        /week — недельная статистика
        /add Клиент; описание; минуты [; дата] — добавить без AI
        /edit N минуты | /edit N текст описания
        /delete N — исключить задачу N
        /templates — шаблоны и управление ими
        /projects — проекты Clockify и алиасы; /alias алиас = Клиент
        /refresh — обновить каталог и записи Clockify
        /dayoff [дата] · /vacation дд.мм-дд.мм · /sick [дата] · /workday дата
        /pending — неутверждённые дни и проблемы синхронизации
        /status — состояние интеграций
        /settings [target минуты | hours 08:00-16:00]
        """;

    public async Task<IReadOnlyList<BotReply>> HandleTextAsync(string text, bool isVoice, CancellationToken ct)
    {
        text = text.Trim();
        if (text.StartsWith('/')) return await HandleCommandAsync(text, ct);
        if (text.Length > 4000) return ["Сообщение слишком длинное."];

        if (!parser.IsConfigured) return ["AI не настроен. Используйте /add Клиент; описание; минуты"];
        ParsedMessage parsed;
        try
        {
            parsed = await parser.ParseAsync(text, await BuildContextAsync(ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "AI parsing failed");
            return ["Не удалось распознать сообщение (AI недоступен). Сообщение сохранено. Добавьте задачу вручную: /add Клиент; описание; минуты"];
        }
        return await ExecuteIntentAsync(parsed, isVoice ? EntrySource.UserVoice : EntrySource.UserText, ct);
    }

    private async Task<ParseContext> BuildContextAsync(CancellationToken ct)
    {
        var clients = await db.Projects.AsNoTracking().Where(p => !p.Archived && p.ClientName != null)
            .Select(p => p.ClientName!).Distinct().ToListAsync(ct);
        if (clients.Count == 0) clients = await db.Templates.AsNoTracking().Where(t => t.ClientName != "*").Select(t => t.ClientName).Distinct().ToListAsync(ct);
        var day = await days.LoadAsync(time.Today, ct);
        var current = day is null ? [] : WorkDayService.Visible(day)
            .Select((e, i) => $"{i + 1}. {e.Project?.ClientName ?? e.RawClient} — {e.Description} — {(e.DurationSeconds ?? 0) / 60} мин").ToList();
        return new ParseContext(time.Today, clients, current);
    }

    private async Task<IReadOnlyList<BotReply>> ExecuteIntentAsync(ParsedMessage p, EntrySource source, CancellationToken ct)
    {
        var replies = new List<BotReply>();
        var date = time.ParseDate(p.Date) ?? time.Today;
        switch (p.Intent)
        {
            case UserIntent.AddTasks when p.Tasks.Count > 0:
                replies.AddRange(await AddTasksAsync(p.Tasks, source, ct));
                break;
            case UserIntent.UpdateTask when p.TaskNumber is not null:
            {
                var e = await entries.FindByNumberAsync(date, p.TaskNumber.Value, ct);
                if (e is null) { replies.Add($"Задача №{p.TaskNumber} не найдена. Посмотрите номера в /today."); break; }
                if (p.DurationMinutes is > 0) replies.Add(await entries.SetDurationAsync(e.Id, p.DurationMinutes.Value, ct));
                if (!string.IsNullOrWhiteSpace(p.NewDescription)) replies.Add(await entries.SetDescriptionAsync(e.Id, p.NewDescription, ct));
                if (replies.Count == 0) replies.Add("Что изменить? Например: «задача 3 — 45 минут».");
                break;
            }
            case UserIntent.DeleteTask when p.TaskNumber is not null:
            {
                var e = await entries.FindByNumberAsync(date, p.TaskNumber.Value, ct);
                replies.Add(e is null
                    ? new BotReply($"Задача №{p.TaskNumber} не найдена.")
                    : new BotReply($"Исключить №{p.TaskNumber}: {e.Description}?", [[new Button("🚫 Исключить", $"ex:{e.Id}"), new Button("Оставить", "noop")]]));
                break;
            }
            case UserIntent.UpdateTask or UserIntent.DeleteTask:
                replies.Add(new BotReply("Какую задачу? Выберите в списке:", (await EntryPickerAsync(date, "ed", ct))));
                break;
            case UserIntent.ViewTimesheet:
                replies.AddRange((await generator.GenerateAsync(date, createRevision: true, ct)).Messages);
                break;
            case UserIntent.ApproveTimesheet:
                replies.Add("Утверждение выполняется только кнопкой «Утвердить и записать» под актуальной сводкой (/summary).");
                break;
            case UserIntent.RejectTimesheet:
                replies.Add("Хорошо, ничего не отправляю. Исправьте задачи и запросите /summary.");
                break;
            case UserIntent.SetDayOff:
            {
                var to = time.ParseDate(p.DateTo) ?? date;
                var kind = p.DayOffKind switch { "vacation" => DayKind.Vacation, "sick" => DayKind.SickLeave, "workday" => DayKind.WeekendWork, _ => DayKind.DayOff };
                replies.Add(new BotReply($"Отметить {date:dd.MM}{(to != date ? $"–{to:dd.MM}" : "")} как {KindText(kind)}?",
                    [[new Button("✅ Да", $"do:{date:yyyyMMdd}:{to:yyyyMMdd}:{(int)kind}"), new Button("✖ Нет", "noop")]]));
                break;
            }
            case UserIntent.UpdateTemplate:
                replies.Add(await templates.ListAsync(ct));
                break;
            case UserIntent.ChangeWorkingHours:
                replies.Add("Рабочие часы и норма меняются командой /settings hours 08:00-16:00 или /settings target 480.");
                break;
            case UserIntent.ViewHistory:
                replies.Add(await weekly.BuildAsync(date, ct));
                break;
            default:
                replies.Add("Не понял сообщение. " + (p.Clarifications.Count > 0 ? string.Join(" ", p.Clarifications) : "Опишите задачу: клиент, что сделано, сколько времени."));
                break;
        }
        if (p.Clarifications.Count > 0 && p.Intent != UserIntent.Unknown) replies.Add("❓ " + string.Join("\n❓ ", p.Clarifications));
        return replies;
    }

    private async Task<List<BotReply>> AddTasksAsync(IReadOnlyList<ParsedTask> tasks, EntrySource source, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buttons = new List<IReadOnlyList<Button>>();
        foreach (var t in tasks.Take(15))
        {
            var date = time.ParseDate(t.Date) ?? time.Today;
            if (date > time.Today) { sb.AppendLine($"⛔ «{t.Description}»: будущая дата {date:dd.MM} — записываются только выполненные задачи."); continue; }
            if (date < time.Today.AddDays(-45)) { sb.AppendLine($"⛔ «{t.Description}»: дата {date:dd.MM.yyyy} слишком давняя."); continue; }

            var o = await entries.AddAsync(new AddTaskInput(date, t.Client, t.Project, t.Description, t.DurationMinutes, t.DurationIsEstimated, source), ct);
            var e = o.Entry;
            var who = o.Resolution.Project?.DisplayName ?? t.Client ?? "?";
            var dur = e.DurationSeconds is > 0 ? TextNormalizer.FormatMinutes(e.DurationSeconds.Value) : "время не указано";
            var est = e.DurationSource == DurationSource.TemplateEstimate ? " (оценка по шаблону)" : e.DurationSource == DurationSource.UserEstimate ? " (оценка)" : "";
            var dateText = date != time.Today ? $" [{date:dd.MM}]" : "";
            sb.AppendLine($"{(o.UpdatedExisting ? "♻️ обновлено" : "➕")}{dateText} {who} — {e.Description} — {dur}{est}");

            if (e.Status == EntryStatus.NeedsClarification)
            {
                sb.AppendLine($"   ❓ {e.ClarificationNote}");
                if (e.ProjectId is null)
                    foreach (var c in o.Resolution.Candidates.Take(6))
                        buttons.Add([new Button(Short(c.DisplayName), $"pp:{e.Id}:{c.Id}")]);
                else
                    buttons.Add(DurationButtons(e.Id));
            }
            if (o.DependencySuggestion is { } s)
            {
                sb.AppendLine($"💡 Предложение: {s.Description} — {TextNormalizer.FormatMinutes(s.DurationSeconds ?? 0)} (оценка). Было сделано?");
                buttons.Add([new Button("✅ Да, выполнено", $"sg:{s.Id}"), new Button("✖ Нет", $"sx:{s.Id}")]);
            }
            var dayEntity = await db.WorkDays.AsNoTracking().FirstAsync(d => d.Id == e.WorkDayId, ct);
            if (dayEntity.Status == WorkDayStatus.RevisionRequired)
                sb.AppendLine($"   ℹ️ день {date:dd.MM} уже записан в Clockify — изменения войдут в новую ревизию (/summary {date:dd.MM}).");
        }
        var today = await days.LoadAsync(time.Today, ct);
        if (today is not null)
        {
            var total = today.Entries.Where(x => x.CountsTowardsTotal).Sum(x => x.DurationSeconds ?? 0);
            sb.AppendLine($"\nСегодня: {TextNormalizer.FormatMinutes(total)} из {TextNormalizer.FormatMinutes(today.TargetMinutes * 60)}");
        }
        return [new BotReply(sb.ToString().TrimEnd(), buttons.Count > 0 ? buttons : null)];
    }

    private static IReadOnlyList<Button> DurationButtons(int entryId) =>
        new[] { 10, 15, 20, 30, 45, 60, 90, 120 }.Select(m => new Button(m < 60 ? $"{m}м" : $"{m / 60.0:0.#}ч", $"du:{entryId}:{m}")).ToList();

    private static string Short(string s) => s.Length <= 40 ? s : s[..39] + "…";

    private async Task<IReadOnlyList<IReadOnlyList<Button>>> EntryPickerAsync(DateOnly date, string prefix, CancellationToken ct)
    {
        var day = await days.LoadAsync(date, ct);
        if (day is null) return [];
        return WorkDayService.Visible(day).Where(e => !e.IsManualClockify).Select((e, i) => (e, i))
            .Take(30).Select(x => (IReadOnlyList<Button>)[new Button(Short($"{x.i + 1}. {x.e.Description}"), $"{prefix}e:{x.e.Id}")]).ToList();
    }

    // ---------------- Commands ----------------

    public async Task<IReadOnlyList<BotReply>> HandleCommandAsync(string text, CancellationToken ct)
    {
        var space = text.IndexOf(' ');
        var cmd = (space < 0 ? text : text[..space]).ToLowerInvariant();
        var at = cmd.IndexOf('@');
        if (at > 0) cmd = cmd[..at];
        var args = space < 0 ? "" : text[(space + 1)..].Trim();

        switch (cmd)
        {
            case "/start" or "/help":
                return [Help];
            case "/today":
                return await TodayAsync(time.Today, ct);
            case "/yesterday":
                return (await generator.GenerateAsync(await PreviousWorkingDayAsync(ct), true, ct)).Messages;
            case "/summary":
                return (await generator.GenerateAsync(time.ParseDate(args) ?? time.Today, true, ct)).Messages;
            case "/week":
                return [await weekly.BuildAsync(time.ParseDate(args) ?? time.Today, ct)];
            case "/add":
                return await ManualAddAsync(args, ct);
            case "/edit":
                return [await EditAsync(args, ct)];
            case "/delete":
            {
                if (!int.TryParse(args, out var n)) return ["Формат: /delete N"];
                var e = await entries.FindByNumberAsync(time.Today, n, ct);
                return e is null ? [$"Задача №{n} не найдена."] : [await entries.ExcludeAsync(e.Id, ct)];
            }
            case "/templates":
                return [await templates.ListAsync(ct)];
            case "/template_set" or "/template_off" or "/template_on":
                return [await TemplateCommandAsync(cmd, args, ct)];
            case "/template_add":
                return [await TemplateAddAsync(args, ct)];
            case "/projects":
                return TimesheetGenerator.Paginate(await ProjectsAsync(ct), null);
            case "/alias":
                return [await AliasAsync(args, ct)];
            case "/refresh":
            {
                if (!clockify.IsConfigured) return ["Clockify не настроен (CLOCKIFY_API_KEY)."];
                var r = await catalog.RefreshAsync(ct);
                var invalid = await catalog.ValidateTemplatesAsync(ct);
                var list = new List<BotReply> { r + (invalid.Count > 0 ? "\n⚠️ Шаблоны без проекта в Clockify:\n" + string.Join("\n", invalid) : "") };
                list.AddRange((await generator.GenerateAsync(time.Today, true, ct)).Messages);
                return list;
            }
            case "/dayoff":
                return [await calendar.SetAsync(time.ParseDate(args) ?? time.Today, time.ParseDate(args) ?? time.Today, DayKind.DayOff, "выходной", ct)];
            case "/sick":
                return [await calendar.SetAsync(time.ParseDate(args) ?? time.Today, time.ParseDate(args) ?? time.Today, DayKind.SickLeave, "больничный", ct)];
            case "/workday":
            {
                var d = time.ParseDate(args);
                return d is null ? ["Формат: /workday дд.мм"] : [await calendar.SetAsync(d.Value, d.Value, DayKind.WeekendWork, "работа в выходной", ct)];
            }
            case "/vacation":
            {
                var parts = args.Split('-', 2, StringSplitOptions.TrimEntries);
                var from = parts.Length > 0 ? time.ParseDate(parts[0]) : null;
                var to = parts.Length > 1 ? time.ParseDate(parts[1]) : from;
                return from is null || to is null ? ["Формат: /vacation дд.мм-дд.мм"] : [await calendar.SetAsync(from.Value, to.Value, DayKind.Vacation, "отпуск", ct)];
            }
            case "/pending":
                return await PendingAsync(ct);
            case "/status":
                return [await StatusAsync(ct)];
            case "/settings":
                return [await SettingsAsync(args, ct)];
            default:
                return ["Неизвестная команда. /help — список команд."];
        }
    }

    private async Task<IReadOnlyList<BotReply>> TodayAsync(DateOnly date, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        var day = await days.EnsureDayAsync(date, ct);
        return generator.Format(day, rule, null, null, [], "Для утверждения: /summary");
    }

    private async Task<DateOnly> PreviousWorkingDayAsync(CancellationToken ct)
    {
        var d = time.Today.AddDays(-1);
        for (var i = 0; i < 10; i++, d = d.AddDays(-1))
            if ((await days.GetRuleAsync(d, ct)).IsWorking) return d;
        return time.Today.AddDays(-1);
    }

    private async Task<IReadOnlyList<BotReply>> ManualAddAsync(string args, CancellationToken ct)
    {
        var parts = args.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || !int.TryParse(parts[2], out var minutes))
        {
            if (args.Length > 0 && parser.IsConfigured) return await HandleTextAsync(args, false, ct);
            return ["Формат: /add Клиент; описание; минуты [; дата]"];
        }
        var date = parts.Length > 3 ? time.ParseDate(parts[3]) : null;
        return await AddTasksAsync([new ParsedTask(parts[0], null, parts[1], minutes, true, date?.ToString("yyyy-MM-dd"))], EntrySource.UserText, ct);
    }

    private async Task<string> EditAsync(string args, CancellationToken ct)
    {
        var parts = args.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !int.TryParse(parts[0], out var n)) return "Формат: /edit N минуты  или  /edit N новое описание";
        var e = await entries.FindByNumberAsync(time.Today, n, ct);
        if (e is null) return $"Задача №{n} не найдена.";
        return int.TryParse(parts[1], out var minutes)
            ? await entries.SetDurationAsync(e.Id, minutes, ct)
            : await entries.SetDescriptionAsync(e.Id, parts[1], ct);
    }

    private async Task<BotReply> TemplateCommandAsync(string cmd, string args, CancellationToken ct)
    {
        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1 || !int.TryParse(parts[0], out var id)) return "Укажите ID шаблона (см. /templates).";
        if (cmd == "/template_set")
        {
            if (parts.Length < 2 || !int.TryParse(parts[1], out var m) || m <= 0 || m > 600) return "Формат: /template_set ID минуты";
            return await templates.StageAsync(new TemplateChange("set", id, m, null), ct);
        }
        return await templates.StageAsync(new TemplateChange(cmd == "/template_off" ? "off" : "on", id, null, null), ct);
    }

    private async Task<BotReply> TemplateAddAsync(string args, CancellationToken ct)
    {
        var p = args.Split(';', StringSplitOptions.TrimEntries);
        if (p.Length < 5 || !int.TryParse(p[4], out var minutes) || minutes <= 0)
            return "Формат: /template_add daily|weekly:пн,ср|additional; Клиент; Проект; описание; минуты";
        var kindPart = p[0].ToLowerInvariant();
        var t = new TaskTemplate
        {
            ClientName = p[1], ProjectName = p[2], Description = TextNormalizer.Description(p[3]), DefaultMinutes = minutes,
        };
        if (kindPart == "daily") t.Kind = TemplateKind.Daily;
        else if (kindPart.StartsWith("weekly:"))
        {
            t.Kind = TemplateKind.Weekly;
            t.Days = RecurringTaskService.ParseDays(kindPart[7..]);
            if (t.Days == WeekDays.None) return "Не распознаны дни недели (пн,вт,ср,чт,пт,сб,вс).";
        }
        else if (kindPart == "additional") t.Kind = TemplateKind.Additional;
        else return "Тип: daily, weekly:пн,ср или additional.";
        return await templates.StageAsync(new TemplateChange("add", null, null, t), ct);
    }

    private async Task<string> ProjectsAsync(CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking().Where(p => !p.Archived).OrderBy(p => p.ClientName).ThenBy(p => p.Name).ToListAsync(ct);
        var aliases = await db.Aliases.AsNoTracking().OrderBy(a => a.ClientName).ToListAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine(projects.Count == 0 ? "Каталог пуст — выполните /refresh." : $"Проекты Clockify ({projects.Count}):");
        foreach (var p in projects) sb.AppendLine($"• {p.DisplayName}{(p.Billable ? " 💰" : "")}");
        sb.AppendLine("\nАлиасы:");
        foreach (var g in aliases.GroupBy(a => a.ClientName)) sb.AppendLine($"• {g.Key}: {string.Join(", ", g.Select(a => a.Alias))}");
        sb.AppendLine("\nДобавить: /alias алиас = Клиент · удалить: /alias -алиас");
        return sb.ToString();
    }

    private async Task<string> AliasAsync(string args, CancellationToken ct)
    {
        if (args.StartsWith('-'))
        {
            var name = args[1..].Trim().ToLowerInvariant();
            var a = await db.Aliases.FirstOrDefaultAsync(x => x.Alias == name, ct);
            if (a is null) return "Алиас не найден.";
            db.Aliases.Remove(a);
            await db.SaveChangesAsync(ct);
            return $"Алиас «{name}» удалён.";
        }
        var parts = args.Split('=', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length < 2) return "Формат: /alias алиас = Клиент";
        var clients = await db.Projects.AsNoTracking().Where(p => p.ClientName != null).Select(p => p.ClientName!).Distinct().ToListAsync(ct);
        var client = clients.FirstOrDefault(c => TextNormalizer.Key(c) == TextNormalizer.Key(parts[1]));
        if (client is null) return $"Клиент «{parts[1]}» не найден в каталоге Clockify.";
        var alias = parts[0].ToLowerInvariant();
        if (await db.Aliases.AnyAsync(x => x.Alias == alias, ct)) return "Такой алиас уже есть.";
        db.Aliases.Add(new ProjectAlias { Alias = alias, ClientName = client });
        await db.SaveChangesAsync(ct);
        return $"Алиас «{alias}» → {client}.";
    }

    private async Task<IReadOnlyList<BotReply>> PendingAsync(CancellationToken ct)
    {
        var from = time.Today.AddDays(-14);
        var open = await db.WorkDays.AsNoTracking().Where(d => d.Date >= from && d.Date <= time.Today && d.Status != WorkDayStatus.Synced)
            .OrderBy(d => d.Date).ToListAsync(ct);
        var sb = new StringBuilder("⏳ Незакрытые дни (14 дней):\n");
        var buttons = new List<IReadOnlyList<Button>>();
        foreach (var d in open)
        {
            if (!(await days.GetRuleAsync(d.Date, ct)).IsWorking && d.Status == WorkDayStatus.Draft) continue;
            sb.AppendLine($"• {d.Date:dd.MM} — {TimesheetGenerator.StatusText(d.Status)}");
            buttons.Add([new Button($"Сводка {d.Date:dd.MM}", $"rf:{d.Date:yyyyMMdd}")]);
        }
        var conflicts = await db.Outbox.AsNoTracking().Where(o => o.Status == OutboxStatus.NeedsManualReview || o.Status == OutboxStatus.Failed)
            .OrderBy(o => o.Id).Take(10).ToListAsync(ct);
        if (conflicts.Count > 0)
        {
            sb.AppendLine("\n⚠️ Проблемы синхронизации:");
            foreach (var c in conflicts)
            {
                sb.AppendLine($"• #{c.Id} {c.Type}: {c.LastError}");
                if (c.Status == OutboxStatus.NeedsManualReview)
                    buttons.Add([new Button($"#{c.Id} применить наше", $"cf:{c.Id}:1"), new Button($"#{c.Id} оставить Clockify", $"cf:{c.Id}:0")]);
            }
        }
        var approved = await db.Revisions.AsNoTracking().Where(r => r.Status == RevisionStatus.Approved &&
            db.Outbox.Any(o => o.RevisionId == r.Id && !o.Started && o.Status == OutboxStatus.Pending)).ToListAsync(ct);
        foreach (var r in approved) buttons.Add([new Button($"Отменить утверждение v{r.Version}", $"ca:{r.Id}")]);
        return TimesheetGenerator.Paginate(sb.ToString(), buttons.Count > 0 ? buttons : null);
    }

    private async Task<string> StatusAsync(CancellationToken ct)
    {
        var sb = new StringBuilder("🩺 Статус\n");
        sb.AppendLine($"Время: {time.NowLocal:dd.MM.yyyy HH:mm} ({time.Zone.Id})");
        sb.AppendLine($"AI: {(parser.IsConfigured ? "настроен" : "не настроен")}");
        if (clockify.IsConfigured)
        {
            try
            {
                var u = await clockify.GetCurrentUserAsync(ct);
                var s = await catalog.GetSettingsAsync(ct);
                sb.AppendLine($"Clockify: OK ({u.Name}), workspace {s.ClockifyWorkspaceId ?? u.ActiveWorkspace}");
            }
            catch (Exception ex) when (ex is ClockifyApiException or HttpRequestException)
            {
                sb.AppendLine($"Clockify: ошибка — {ex.Message}");
            }
        }
        else sb.AppendLine("Clockify: не настроен");
        var queue = await db.Outbox.AsNoTracking().Where(o => o.Status == OutboxStatus.Pending || o.Status == OutboxStatus.InProgress).ToListAsync(ct);
        var oldest = queue.Count > 0 ? queue.Min(o => o.CreatedUtc) : (DateTime?)null;
        sb.AppendLine($"Очередь синхронизации: {queue.Count}" + (oldest is not null ? $", старейшая {(time.NowUtc - oldest.Value).TotalMinutes:0} мин" : ""));
        var lastSync = await db.SyncLogs.AsNoTracking().OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
        if (lastSync is not null) sb.AppendLine($"Последняя операция: {time.ToLocal(lastSync.CreatedUtc):dd.MM HH:mm} — {lastSync.Status}");
        sb.AppendLine($"Проектов в каталоге: {await db.Projects.CountAsync(p => !p.Archived, ct)}");
        return sb.ToString();
    }

    private async Task<string> SettingsAsync(string args, CancellationToken ct)
    {
        var s = await catalog.GetSettingsAsync(ct);
        var parts = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && parts[0] == "target" && int.TryParse(parts[1], out var target) && target is > 0 and <= 900)
        {
            s.TargetMinutes = target;
            await db.SaveChangesAsync(ct);
            return $"Норма: {target} мин (для новых дней).";
        }
        if (parts.Length == 2 && parts[0] == "hours")
        {
            var hp = parts[1].Split('-', StringSplitOptions.TrimEntries);
            if (hp.Length == 2 && TimeOnly.TryParse(hp[0], CultureInfo.InvariantCulture, out var a) &&
                TimeOnly.TryParse(hp[1], CultureInfo.InvariantCulture, out var b) && b > a)
            {
                s.WorkStart = a;
                s.WorkEnd = b;
                await db.SaveChangesAsync(ct);
                return $"Рабочее окно: {a:HH\\:mm}–{b:HH\\:mm}.";
            }
            return "Формат: /settings hours 08:00-16:00";
        }
        return $"""
            ⚙️ Настройки
            Часовой пояс: {s.TimeZone}
            Рабочее окно: {s.WorkStart:HH\:mm}–{s.WorkEnd:HH\:mm} (без обеда)
            Норма: {s.TargetMinutes} мин
            Сводка: {s.SummaryTime:HH\:mm}, напоминание: {s.ReminderTime:HH\:mm}, недельная — пятница {s.ReminderTime:HH\:mm}
            Workspace: {s.ClockifyWorkspaceId ?? "не определён"}

            Изменить: /settings target 480 · /settings hours 08:00-16:00
            """;
    }

    private static string KindText(DayKind k) => k switch
    {
        DayKind.Vacation => "отпуск", DayKind.SickLeave => "больничный", DayKind.WeekendWork => "рабочий день", _ => "выходной",
    };

    // ---------------- Callbacks ----------------

    public async Task<CallbackOutcome> HandleCallbackAsync(string data, long userId, CancellationToken ct)
    {
        var p = data.Split(':');
        int Arg(int i) => int.Parse(p[i], CultureInfo.InvariantCulture);
        switch (p[0])
        {
            case "noop":
                return new("Ок", []);
            case "ap":
            {
                var r = await approval.ApproveAsync(Arg(1), p[2], userId, ct);
                var replies = new List<BotReply> { r.Message };
                if (r.Approved)
                {
                    var report = await sync.ProcessPendingAsync(ct);
                    if (report.Pending > 0) replies.Add($"Отложено до повтора: {report.Pending} операций (сеть/лимиты Clockify).");
                    var rev = await db.Revisions.AsNoTracking().FirstAsync(x => x.Id == r.RevisionId, ct);
                    if (report.Succeeded == 0 && report.Pending == 0 && report.Failed == 0 && report.ManualReview == 0)
                        replies.Add(new BotReply("Нет операций для отправки.", null));
                    _ = rev;
                }
                return new(r.Approved ? "Утверждено" : "Не утверждено", replies);
            }
            case "ca":
                return new(null, [await approval.CancelAsync(Arg(1), ct)]);
            case "rf":
            {
                var date = DateOnly.ParseExact(p[1], "yyyyMMdd", CultureInfo.InvariantCulture);
                return new("Обновляю…", (await generator.GenerateAsync(date, true, ct)).Messages);
            }
            case "sg" or "sx":
            {
                var msg = await entries.ConfirmSuggestionAsync(Arg(1), p[0] == "sg", ct);
                return new(p[0] == "sg" ? "Подтверждено" : "Отклонено", [new BotReply(msg, [[new Button("🔄 Обновить сводку", $"rf:{await DayDateAsync(Arg(1), ct):yyyyMMdd}")]])]);
            }
            case "ex":
                return new("Исключено", [await entries.ExcludeAsync(Arg(1), ct)]);
            case "du":
                return new("Сохранено", [await entries.SetDurationAsync(Arg(1), Arg(2), ct)]);
            case "pp":
                return new("Сохранено", [await entries.SetProjectAsync(Arg(1), Arg(2), ct)]);
            case "cl":
                return new(null, [await ClarifyAsync(Arg(1), ct)]);
            case "ed" or "xl":
            {
                var dayId = Arg(1);
                var day = await db.WorkDays.AsNoTracking().FirstOrDefaultAsync(d => d.Id == dayId, ct);
                if (day is null) return new("День не найден", []);
                var picker = await EntryPickerAsync(day.Date, p[0] == "ed" ? "ed" : "xl", ct);
                return new(null, [new BotReply(p[0] == "ed" ? "Какую задачу изменить?" : "Какую задачу исключить?", picker)]);
            }
            case "ede":
                return new(null, [new BotReply("Новая продолжительность (или пришлите /edit N новое описание):", [DurationButtons(Arg(1))])]);
            case "xle":
                return new("Исключено", [await entries.ExcludeAsync(Arg(1), ct)]);
            case "do":
            {
                var from = DateOnly.ParseExact(p[1], "yyyyMMdd", CultureInfo.InvariantCulture);
                var to = DateOnly.ParseExact(p[2], "yyyyMMdd", CultureInfo.InvariantCulture);
                return new("Сохранено", [await calendar.SetAsync(from, to, (DayKind)Arg(3), null, ct)]);
            }
            case "pa" or "pc":
                return new(null, [await templates.ApplyAsync(Arg(1), p[0] == "pa", ct)]);
            case "cf":
            {
                var msg = await sync.ResolveConflictAsync(long.Parse(p[1], CultureInfo.InvariantCulture), p[2] == "1", ct);
                if (p[2] == "1") await sync.ProcessPendingAsync(ct);
                return new(null, [msg]);
            }
            default:
                return new("Кнопка устарела", []);
        }
    }

    private async Task<DateOnly> DayDateAsync(int entryId, CancellationToken ct) =>
        await db.WorkEntries.AsNoTracking().Where(e => e.Id == entryId).Select(e => e.WorkDay!.Date).FirstOrDefaultAsync(ct);

    private async Task<BotReply> ClarifyAsync(int entryId, CancellationToken ct)
    {
        var e = await db.WorkEntries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == entryId, ct);
        if (e is null) return "Запись не найдена.";
        if (e.ProjectId is not null) return new BotReply($"«{e.Description}»: укажите продолжительность", [DurationButtons(e.Id)]);
        var all = await db.Projects.AsNoTracking().Where(p => !p.Archived).ToListAsync(ct);
        var aliases = await db.Aliases.AsNoTracking().ToListAsync(ct);
        var res = ProjectMatcher.Resolve(e.RawClient, null, all, aliases, "");
        var candidates = res.Candidates.Count > 0 ? res.Candidates : all.Take(10).ToList();
        return new BotReply($"«{e.Description}»: выберите проект", candidates.Take(10).Select(c => (IReadOnlyList<Button>)[new Button(Short(c.DisplayName), $"pp:{e.Id}:{c.Id}")]).ToList());
    }
}
