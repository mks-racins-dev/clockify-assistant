using System.Globalization;
using System.Text;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

public sealed record CallbackOutcome(string? Toast, IReadOnlyList<BotReply> Replies);

/// <summary>
/// Minimal bot: tasks by text/voice, "Сегодня", "Сводка" with Edit / Remove / Approve buttons.
/// Text is data, never an approval — only the approve button writes to Clockify.
/// </summary>
public sealed class AssistantBot(
    IAppDbContext db, TimeContext time, IUserIntentParser parser, WorkDayService days, WorkEntryService entries,
    TimesheetGenerator generator, TimesheetApprovalService approval, ClockifySyncService sync, ClockifyCatalogService catalog,
    IClockifyApi clockify, ILogger<AssistantBot> log)
{
    public const string Help = """
        👋 Как пользоваться:

        1. В течение дня пишите или надиктовывайте, что сделали:
           «по полярис запускала рекламу полтора часа, по uniki отчет час»
           Регулярные задачи бот добавляет сам.
        2. В 16:00 придёт сводка. Поправьте кнопками «Изменить» или «Убрать».
        3. Нажмите «Утвердить и записать» — бот внесёт всё в Clockify.

        Забыли внести прошлый день? «📅 Другой день» → выберите дату → пишите задачи → «✅ Сводка».
        """;

    public async Task<IReadOnlyList<BotReply>> HandleTextAsync(string text, bool isVoice, CancellationToken ct)
    {
        text = text.Trim();
        if (text == BotReply.MenuToday) return await BackToTodayAsync(ct);
        if (text == BotReply.MenuSummary) return await SummaryAsync(await WorkingDateAsync(ct), ct);
        if (text == BotReply.MenuOtherDay) return [await DayPickerAsync(ct)];
        switch (text.ToLowerInvariant().Split('@')[0])
        {
            case "/today":
                return await BackToTodayAsync(ct);
            case "/summary":
                return await SummaryAsync(await WorkingDateAsync(ct), ct);
            case "/refresh":
                return await RefreshAsync(ct);
            case "/start" or "/help":
                return [new BotReply(Help, MainMenu: true)];
        }
        if (text.StartsWith('/')) return [new BotReply(Help, MainMenu: true)];
        if (text.Length > 4000) return ["Сообщение слишком длинное."];
        if (!parser.IsConfigured) return ["Распознавание не настроено (нет OPENAI_API_KEY)."];

        ParsedMessage parsed;
        try
        {
            parsed = await parser.ParseAsync(text, await BuildContextAsync(ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "AI parsing failed");
            return ["Не получилось распознать сообщение. Попробуйте ещё раз чуть позже."];
        }

        // A message that describes work is a new task, even if the model also read a number as "task №N".
        var intent = parsed.Intent is UserIntent.UpdateTask or UserIntent.DeleteTask && parsed.Tasks.Count > 0 ? UserIntent.AddTasks : parsed.Intent;

        return intent switch
        {
            UserIntent.AddTasks when parsed.Tasks.Count > 0 => await AddTasksAsync(parsed.Tasks, isVoice ? EntrySource.UserVoice : EntrySource.UserText, ct),
            UserIntent.UpdateTask when parsed.TaskNumber is not null && parsed.DurationMinutes is > 0 => await UpdateByNumberAsync(parsed.TaskNumber.Value, parsed.DurationMinutes.Value, ct),
            UserIntent.DeleteTask when parsed.TaskNumber is not null => await RemoveByNumberAsync(parsed.TaskNumber.Value, ct),
            UserIntent.ViewTimesheet => await SummaryAsync(await WorkingDateAsync(ct), ct),
            UserIntent.ApproveTimesheet => [new BotReply("Утверждение — только кнопкой «✅ Утвердить и записать» под сводкой.", [[new Button("✅ Показать сводку", $"rf:{time.Today:yyyyMMdd}")]])],
            _ => ["Не поняла задачу. Напишите клиента, что сделано и сколько времени, например: «по uniki отчет час»."],
        };
    }

    private async Task<ParseContext> BuildContextAsync(CancellationToken ct)
    {
        var clients = await db.Projects.AsNoTracking().Where(p => !p.Archived && p.ClientName != null)
            .Select(p => p.ClientName!).Distinct().ToListAsync(ct);
        var day = await days.LoadAsync(time.Today, ct);
        var current = day is null ? [] : WorkDayService.Visible(day)
            .Select((e, i) => $"{i + 1}. {e.Project?.ClientName ?? e.RawClient} — {e.Description} — {(e.DurationSeconds ?? 0) / 60} мин").ToList();
        return new ParseContext(time.Today, clients, current);
    }

    private async Task<IReadOnlyList<BotReply>> DayViewAsync(DateOnly date, CancellationToken ct)
    {
        var rule = await days.GetRuleAsync(date, ct);
        var day = await days.EnsureDayAsync(date, ct);
        return generator.Format(day, rule, null, null, [], null);
    }

    /// <summary>The day new tasks go to: today, or the day picked with "📅 Другой день" (until midnight).</summary>
    private async Task<DateOnly> WorkingDateAsync(CancellationToken ct) =>
        (await catalog.GetSettingsAsync(ct)).WorkingDate(time.Today);

    private async Task SetWorkingDateAsync(DateOnly? date, CancellationToken ct)
    {
        var s = await catalog.GetSettingsAsync(ct);
        s.ActiveDate = date;
        s.ActiveDateSetOn = date is null ? null : time.Today;
        await db.SaveChangesAsync(ct);
    }

    private async Task<IReadOnlyList<BotReply>> BackToTodayAsync(CancellationToken ct)
    {
        await SetWorkingDateAsync(null, ct);
        return await DayViewAsync(time.Today, ct);
    }

    /// <summary>Last 10 days as buttons (today first); weekends and holidays are marked 🏖.</summary>
    private async Task<BotReply> DayPickerAsync(CancellationToken ct)
    {
        var buttons = new List<Button>();
        // Order: today, yesterday, tomorrow, then older dates.
        var dates = new[] { time.Today, time.Today.AddDays(-1), time.Today.AddDays(1) }
            .Concat(Enumerable.Range(2, 8).Select(i => time.Today.AddDays(-i)));
        foreach (var d in dates)
        {
            var off = (await days.GetRuleAsync(d, ct)).IsWorking ? "" : " 🏖";
            var label = d == time.Today.AddDays(1) ? "завтра" : d == time.Today ? "сегодня" : d == time.Today.AddDays(-1) ? "вчера"
                : $"{d:dd.MM} {TimesheetGenerator.Ru(d.DayOfWeek)}";
            buttons.Add(new Button(label + off, $"dt:{d:yyyyMMdd}"));
        }
        var rows = buttons.Chunk(2).Select(r => (IReadOnlyList<Button>)r.ToList()).ToList();
        return new BotReply("За какой день добавляем задачи?", rows);
    }

    private async Task<IReadOnlyList<BotReply>> SummaryAsync(DateOnly date, CancellationToken ct) =>
        (await generator.GenerateAsync(date, createRevision: true, ct)).Messages;

    private async Task<IReadOnlyList<BotReply>> RefreshAsync(CancellationToken ct)
    {
        if (!clockify.IsConfigured) return ["Clockify не настроен (нет CLOCKIFY_API_KEY)."];
        var result = await catalog.RefreshAsync(ct);
        var missing = await catalog.ValidateTemplatesAsync(ct);
        return [result + (missing.Count > 0 ? "\n\n⚠️ Не нашла в Clockify проекты для задач:\n" + string.Join("\n", missing) : "")];
    }

    private async Task<IReadOnlyList<BotReply>> AddTasksAsync(IReadOnlyList<ParsedTask> tasks, EntrySource source, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buttons = new List<IReadOnlyList<Button>>();
        var workingDate = await WorkingDateAsync(ct);
        foreach (var t in tasks.Take(15))
        {
            var date = time.ParseDate(t.Date) ?? workingDate;
            if (date > time.Today.AddDays(1)) { sb.AppendLine($"⛔ «{t.Description}»: дальше завтрашнего дня записывать нельзя."); continue; }

            var o = await entries.AddAsync(new AddTaskInput(date, t.Client, t.Project, t.Description, t.DurationMinutes, true, source), ct);
            var e = o.Entry;
            var who = o.Resolution.Project?.DisplayName ?? t.Client ?? "?";
            var dur = e.DurationSeconds is > 0 ? TextNormalizer.FormatMinutes(e.DurationSeconds.Value) : "время?";
            var dateText = date != time.Today ? $" [{date:dd.MM}]" : "";
            sb.AppendLine($"{(o.UpdatedExisting ? "♻️" : "➕")}{dateText} {who} — {e.Description} — {dur}");

            if (e.Status == EntryStatus.NeedsClarification)
            {
                if (e.ProjectId is null)
                {
                    sb.AppendLine("   ❓ какой проект?");
                    var (list, rows) = ProjectChoice(e.Id, o.Resolution.Candidates.Take(6).ToList());
                    sb.Append(list);
                    buttons.AddRange(rows);
                }
                else
                {
                    sb.AppendLine("   ❓ сколько времени?");
                    buttons.Add(DurationButtons(e.Id));
                }
            }
        }
        var current = await days.LoadAsync(workingDate, ct);
        if (current is not null)
        {
            var total = current.Entries.Where(x => x.CountsTowardsTotal).Sum(x => x.DurationSeconds ?? 0);
            var label = workingDate == time.Today ? "Сегодня" : $"За {workingDate:dd.MM}";
            sb.AppendLine($"\n{label}: {TextNormalizer.FormatMinutes(total)} из {TextNormalizer.FormatMinutes(current.TargetMinutes * 60)}");
        }
        return [new BotReply(sb.ToString().TrimEnd(), buttons.Count > 0 ? buttons : null)];
    }

    private async Task<IReadOnlyList<BotReply>> UpdateByNumberAsync(int number, int minutes, CancellationToken ct)
    {
        var e = await entries.FindByNumberAsync(await WorkingDateAsync(ct), number, ct);
        if (e is null) return [$"Задачи №{number} нет. Нажмите «📋 Сегодня»."];
        // Never change an entry from free text silently: the parser may have misread a number. Ask first.
        var was = e.DurationSeconds is > 0 ? TextNormalizer.FormatMinutes(e.DurationSeconds.Value) : "без времени";
        return [new BotReply($"Изменить №{number} «{e.Description}»: {was} → {TextNormalizer.FormatMinutes(minutes * 60)}?",
            [[new Button("✅ Да, изменить", $"du:{e.Id}:{minutes}"), new Button("✖ Нет", "nx")]])];
    }

    private async Task<IReadOnlyList<BotReply>> RemoveByNumberAsync(int number, CancellationToken ct)
    {
        var e = await entries.FindByNumberAsync(await WorkingDateAsync(ct), number, ct);
        if (e is null) return [$"Задачи №{number} нет. Нажмите «📋 Сегодня»."];
        return [new BotReply($"Убрать №{number} «{e.Description}»?",
            [[new Button("🚫 Да, убрать", $"ex:{e.Id}"), new Button("✖ Нет", "nx")]])];
    }

    private static IReadOnlyList<Button> DurationButtons(int entryId) =>
        new[] { 5, 10, 15, 20, 30, 45, 60, 90, 120 }.Select(m => new Button(m < 60 ? $"{m}м" : $"{m / 60.0:0.#}ч", $"du:{entryId}:{m}")).ToList();

    /// <summary>Full project names as a numbered list in the text (buttons truncate long labels) plus number buttons, 5 per row.</summary>
    private static (string List, List<IReadOnlyList<Button>> Rows) ProjectChoice(int entryId, IReadOnlyList<CatalogProject> candidates)
    {
        var list = string.Concat(candidates.Select((c, i) => $"{i + 1}. {c.DisplayName}\n"));
        var rows = candidates.Select((c, i) => new Button($"{i + 1}", $"pp:{entryId}:{c.Id}"))
            .Chunk(5).Select(r => (IReadOnlyList<Button>)r).ToList();
        return (list, rows);
    }

    private static string Short(string s) => s.Length <= 40 ? s : s[..39] + "…";

    private async Task<IReadOnlyList<IReadOnlyList<Button>>> EntryPickerAsync(int dayId, string prefix, CancellationToken ct)
    {
        var day = await db.WorkDays.Include(d => d.Entries).ThenInclude(e => e.Project).FirstOrDefaultAsync(d => d.Id == dayId, ct);
        if (day is null) return [];
        return WorkDayService.Visible(day).Select((e, i) => (e, i)).Where(x => !x.e.IsManualClockify && x.e.Status != EntryStatus.Suggested).Take(40)
            .Select(x => (IReadOnlyList<Button>)[new Button(Short($"{x.i + 1}. {x.e.Description}"), $"{prefix}:{x.e.Id}")]).ToList();
    }

    // ---------------- Buttons ----------------

    public async Task<CallbackOutcome> HandleCallbackAsync(string data, long userId, CancellationToken ct)
    {
        var p = data.Split(':');
        int Arg(int i) => int.Parse(p[i], CultureInfo.InvariantCulture);
        switch (p[0])
        {
            case "noop":
                return new("Ок", []);
            case "nx":
                return new("Ничего не изменено", ["Ок, ничего не меняю. Если это была новая задача — напишите клиента словами, например «22games — планирование спринта 20 мин»."]);
            case "ap":
            {
                var r = await approval.ApproveAsync(Arg(1), p[2], userId, ct);
                if (!r.Approved) return new("Не утверждено", [r.Message]);
                var report = await sync.ProcessPendingAsync(ct);
                var replies = new List<BotReply> { r.Message };
                if (report.Pending > 0) replies.Add("Clockify сейчас не отвечает — допишу автоматически в течение нескольких минут.");
                return new("Утверждено", replies);
            }
            case "dt":
            {
                var date = DateOnly.ParseExact(p[1], "yyyyMMdd", CultureInfo.InvariantCulture);
                if (date > time.Today.AddDays(1)) return new("Можно выбрать максимум завтра", []);
                await SetWorkingDateAsync(date == time.Today ? null : date, ct);
                var rule = await days.GetRuleAsync(date, ct);
                var note = date == time.Today
                    ? "Добавляем за сегодня."
                    : $"Теперь задачи добавляются за {date:dd.MM} ({TimesheetGenerator.Ru(date.DayOfWeek)}). Пишите или надиктовывайте, затем «✅ Сводка». Вернуться к сегодня — «📋 Сегодня».";
                if (!rule.IsWorking)
                    note = $"🏖 {date:dd.MM} — {(rule.Kind == DayKind.Holiday ? $"праздник: {rule.Reason}" : "выходной")}. " +
                           "Регулярные задачи за этот день не добавляются. Если работали — напишите задачи, они пойдут в этот день.\n\n" + note;
                var view = await DayViewAsync(date, ct);
                return new(date.ToString("dd.MM"), [note, .. view]);
            }
            case "rf":
                return new("Обновляю…", await SummaryAsync(DateOnly.ParseExact(p[1], "yyyyMMdd", CultureInfo.InvariantCulture), ct));
            case "ed":
                return new(null, [new BotReply("Какую задачу изменить?", await EntryPickerAsync(Arg(1), "ede", ct))]);
            case "xl":
                return new(null, [new BotReply("Какую задачу убрать?", await EntryPickerAsync(Arg(1), "xle", ct))]);
            case "ede":
                return new(null, [new BotReply("Сколько времени?", [DurationButtons(Arg(1))])]);
            case "xle" or "ex":
                return new("Убрано", [await AfterChangeAsync(await entries.ExcludeAsync(Arg(1), ct), Arg(1), ct)]);
            case "sg" or "sx":
                return new(p[0] == "sg" ? "Добавлено" : "Убрано",
                    [await AfterChangeAsync(await entries.ConfirmSuggestionAsync(Arg(1), p[0] == "sg", ct), Arg(1), ct)]);
            case "du":
                return new("Сохранено", [await AfterChangeAsync(await entries.SetDurationAsync(Arg(1), Arg(2), ct), Arg(1), ct)]);
            case "pp":
                return new("Сохранено", [await AfterChangeAsync(await entries.SetProjectAsync(Arg(1), Arg(2), ct), Arg(1), ct)]);
            case "cl":
                return new(null, [await ClarifyAsync(Arg(1), ct)]);
            default:
                return new("Кнопка устарела", []);
        }
    }

    /// <summary>After an edit, offer to show the refreshed summary (the old approve button is no longer valid).</summary>
    private async Task<BotReply> AfterChangeAsync(string message, int entryId, CancellationToken ct)
    {
        var date = await db.WorkEntries.AsNoTracking().Where(e => e.Id == entryId).Select(e => e.WorkDay!.Date).FirstOrDefaultAsync(ct);
        return new BotReply(message, [[new Button("✅ Обновлённая сводка", $"rf:{date:yyyyMMdd}")]]);
    }

    private async Task<BotReply> ClarifyAsync(int entryId, CancellationToken ct)
    {
        var e = await db.WorkEntries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == entryId, ct);
        if (e is null) return "Запись не найдена.";
        if (e.ProjectId is not null) return new BotReply($"«{e.Description}»: сколько времени?", [DurationButtons(e.Id)]);
        var all = await db.Projects.AsNoTracking().Where(p => !p.Archived).ToListAsync(ct);
        var aliases = await db.Aliases.AsNoTracking().ToListAsync(ct);
        var res = ProjectMatcher.Resolve(e.RawClient, null, all, aliases, "");
        var candidates = res.Candidates.Count > 0 ? res.Candidates : all.OrderBy(p => p.ClientName).ToList();
        var (list, rows) = ProjectChoice(e.Id, candidates.Take(20).ToList());
        return new BotReply($"«{e.Description}»: какой проект?\n\n{list}", rows);
    }
}
