using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ClockifyAssistant.UnitTests;

public class WorkDayTests
{
    [Theory]
    [InlineData("2026-11-23", 140)] // Mon
    [InlineData("2026-11-24", 140)] // Tue
    [InlineData("2026-11-25", 180)] // Wed
    [InlineData("2026-11-26", 140)] // Thu
    [InlineData("2026-11-27", 80)] // Fri
    public async Task Baseline_templates_per_weekday(string date, int minutes)
    {
        var d = DateOnly.Parse(date);
        await using var host = await TestHost.CreateAsync(d.ToDateTime(new TimeOnly(9, 0)));
        var total = await host.RunAsync(async sp =>
        {
            var day = await sp.GetRequiredService<WorkDayService>().EnsureDayAsync(d, default);
            return day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0) / 60;
        });
        Assert.Equal(minutes, total);
    }

    [Fact]
    public async Task EnsureDay_is_idempotent()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 9, 0, 0));
        var d = new DateOnly(2026, 11, 23);
        await host.RunAsync(sp => sp.GetRequiredService<WorkDayService>().EnsureDayAsync(d, default));
        await host.RunAsync(sp => sp.GetRequiredService<WorkDayService>().EnsureDayAsync(d, default));
        var count = await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().WorkEntries.CountAsync());
        Assert.Equal(11, count); // 10 daily + 1 Monday weekly
    }

    [Fact]
    public async Task Holiday_has_no_templates()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 18, 9, 0, 0));
        var day = await host.RunAsync(sp => sp.GetRequiredService<WorkDayService>().EnsureDayAsync(new(2026, 11, 18), default));
        Assert.Empty(day.Entries);
        Assert.Equal(0, day.TargetMinutes);
    }
}

public class WorkEntryTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);

    [Fact]
    public async Task Weekly_report_is_updated_not_duplicated()
    {
        await using var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(11, 0)));
        var outcome = await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "uniki", null, "отчет", 60, true, EntrySource.UserText), default));
        Assert.True(outcome.UpdatedExisting);
        Assert.Equal(EntrySource.WeeklyTemplate, outcome.Entry.Source);
        Assert.Equal(DurationSource.UserEstimate, outcome.Entry.DurationSource);
    }

    [Fact]
    public async Task Reported_task_is_confirmed_without_extra_suggestions()
    {
        await using var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(11, 0)));
        var outcome = await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "полярис", null, "запуск рекламной кампании", 90, true, EntrySource.UserVoice), default));
        Assert.Equal(EntryStatus.Confirmed, outcome.Entry.Status);
        Assert.Null(outcome.DependencySuggestion);
    }

    [Fact]
    public async Task Missing_duration_and_unknown_client_need_clarification()
    {
        await using var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(11, 0)));
        var a = await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "Polaris", null, "что-то новое", null, true, EntrySource.UserText), default));
        Assert.Equal(EntryStatus.NeedsClarification, a.Entry.Status);
        var b = await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "Неизвестный", null, "созвон", 30, true, EntrySource.UserText), default));
        Assert.Null(b.Entry.ProjectId);
        Assert.Equal(EntryStatus.NeedsClarification, b.Entry.Status);
    }

    [Fact]
    public async Task Template_estimate_used_when_duration_missing()
    {
        await using var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(11, 0)));
        var a = await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "Polaris", null, "ревизия events manager", null, true, EntrySource.UserText), default));
        Assert.Equal(40 * 60, a.Entry.DurationSeconds);
        Assert.Equal(DurationSource.TemplateEstimate, a.Entry.DurationSource);
    }
}

public class TimesheetFlowTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);

    private static async Task<TestHost> DayWithWorkAsync()
    {
        var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(16, 0)));
        await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "Polaris", null, "настройка кампаний", 120, true, EntrySource.UserText), default));
        return host;
    }

    [Fact]
    public async Task Summary_has_recurring_and_reported_tasks_and_approve_button()
    {
        await using var host = await DayWithWorkAsync();
        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        Assert.Equal((140 + 120) * 60, r.Day!.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0));
        var text = string.Concat(r.Messages.Select(m => m.Text));
        Assert.Contains("Итого: 4 ч 20 мин", text);
        Assert.Contains(r.Messages[^1].Buttons!.SelectMany(b => b), b => b.Data.StartsWith("ap:"));
    }

    [Fact]
    public async Task Short_day_offers_in_passing_tasks_only_up_to_target_and_only_confirmed_count()
    {
        await using var host = await DayWithWorkAsync(); // 140 + 120 = 260 min → 220 min missing
        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        var offered = r.Day!.Entries.Where(e => e.Status == EntryStatus.Suggested).ToList();
        Assert.NotEmpty(offered);
        Assert.True(offered.Sum(e => e.DurationSeconds ?? 0) <= (220 + 10) * 60);
        Assert.DoesNotContain(offered, e => e.Description.Contains("плейсмент")); // no launch today
        Assert.Equal(260 * 60, r.Day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0));
        Assert.Contains("Что из этого вы делали", string.Concat(r.Messages.Select(m => m.Text)));

        // Confirm one, decline another; regenerate → declined one is not offered again.
        var bot = (IServiceProvider sp) => sp.GetRequiredService<AssistantBot>();
        await host.RunAsync(sp => bot(sp).HandleCallbackAsync($"sg:{offered[0].Id}", TestHost.UserId, default));
        await host.RunAsync(sp => bot(sp).HandleCallbackAsync($"sx:{offered[1].Id}", TestHost.UserId, default));
        var r2 = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        Assert.Equal(260 * 60 + offered[0].DurationSeconds, r2.Day!.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0));
        Assert.DoesNotContain(r2.Day.Entries, e => e.Status == EntryStatus.Suggested && e.OccurrenceKey == offered[1].OccurrenceKey);
    }

    [Fact]
    public async Task Placement_check_offered_after_campaign_launch()
    {
        await using var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(16, 0)));
        await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "полярис", null, "запуск рекламной кампании", 90, true, EntrySource.UserVoice), default));
        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        Assert.Contains(r.Day!.Entries, e => e.Status == EntryStatus.Suggested && e.Description.Contains("плейсмент") && e.RawClient == "Polaris");
    }

    [Fact]
    public async Task Existing_clockify_entries_are_ignored_day_is_filled_as_if_empty()
    {
        await using var host = await DayWithWorkAsync();
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Riga");
        var start = TimeZoneInfo.ConvertTimeToUtc(Monday.ToDateTime(new TimeOnly(8, 0)), tz);
        host.Clockify.Entries.Add(new("manual1", "ручная запись", "p3", null, true, start, start.AddHours(1)));

        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        Assert.DoesNotContain(r.Revision!.Entries, e => e.IsManualClockify);
        Assert.Equal((140 + 120) * 60, r.Day!.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0));
        Assert.Contains(r.Revision.Entries, e => e.StartUtc == start); // day starts at 08:00 regardless
    }

    [Fact]
    public async Task Approve_sync_and_reapprove_is_idempotent()
    {
        await using var host = await DayWithWorkAsync();
        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, false, default));
        Assert.Null(r.Revision);
        r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        var rev = r.Revision!;
        var creates = rev.Entries.Count(e => e.Operation == SyncOperationType.Create);

        var a = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        Assert.True(a.Approved, a.Message);
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Equal(creates, host.Clockify.CreateCalls);

        var again = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        Assert.False(again.Approved);
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Equal(creates, host.Clockify.CreateCalls);

        var status = await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().WorkDays.Select(d => d.Status).FirstAsync());
        Assert.Equal(WorkDayStatus.Synced, status);
        Assert.Contains(host.Notifier.Sent, m => m.Text.Contains("записано в Clockify"));
    }

    [Fact]
    public async Task Stale_version_cannot_be_approved()
    {
        await using var host = await DayWithWorkAsync();
        var v1 = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        var v2 = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        Assert.Equal(v1.Version + 1, v2.Version);
        var a = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(v1.Id, v1.PayloadHash[..8], TestHost.UserId, default));
        Assert.False(a.Approved);
        Assert.Contains("устарела", a.Message);
    }

    [Fact]
    public async Task Change_after_summary_invalidates_approval()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "Uniki", null, "новая задача", 30, true, EntrySource.UserText), default));
        var a = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        Assert.False(a.Approved);
    }

    [Fact]
    public async Task Wrong_user_cannot_approve()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        var a = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], 999, default));
        Assert.False(a.Approved);
    }

    [Fact]
    public async Task Lost_post_response_is_reconciled_without_duplicate()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        host.Clockify.LoseNextCreateResponse = true;
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));

        host.Clock.UtcNow = host.Clock.UtcNow.AddHours(1);
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));

        var creates = rev.Entries.Count(e => e.Operation == SyncOperationType.Create);
        Assert.Equal(creates, host.Clockify.Entries.Count);
        var logs = await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().SyncLogs.Select(l => l.Status).ToListAsync());
        Assert.Contains("Reconciled", logs);
    }

    [Fact]
    public async Task Rate_limit_schedules_retry()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        host.Clockify.FailNextWithStatus = 429;
        var report = await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Equal(1, report.Pending);
        host.Clock.UtcNow = host.Clock.UtcNow.AddMinutes(1);
        report = await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Equal(0, report.Pending);
    }

    [Fact]
    public async Task Change_after_sync_creates_revision_with_update_only()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));

        var entryId = await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().WorkEntries
            .Where(e => e.Description == "настройка кампаний").Select(e => e.Id).FirstAsync());
        await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().SetDescriptionAsync(entryId, "настройка и запуск кампаний", default));

        var rev2 = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        Assert.Single(rev2.Entries, e => e.Operation is not null);
        Assert.Equal(SyncOperationType.Update, rev2.Entries.Single(e => e.Operation is not null).Operation);

        var a = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev2.Id, rev2.PayloadHash[..8], TestHost.UserId, default));
        Assert.True(a.Approved, a.Message);
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Contains(host.Clockify.Entries, e => e.Description == "настройка и запуск кампаний");
    }

    [Fact]
    public async Task Manual_edit_in_clockify_is_a_conflict()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));

        var remote = host.Clockify.Entries.First(e => e.Description == "настройка кампаний");
        host.Clockify.Entries.Remove(remote);
        host.Clockify.Entries.Add(remote with { Description = "изменено вручную" });

        var entryId = await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().WorkEntries
            .Where(e => e.Description == "настройка кампаний").Select(e => e.Id).FirstAsync());
        await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().SetDurationAsync(entryId, 100, default));
        var rev2 = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev2.Id, rev2.PayloadHash[..8], TestHost.UserId, default));
        var report = await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Equal(1, report.ManualReview);
        Assert.Contains(host.Clockify.Entries, e => e.Description == "изменено вручную");
    }

    [Fact]
    public async Task Cancel_before_sending()
    {
        await using var host = await DayWithWorkAsync();
        var rev = (await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default))).Revision!;
        await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], TestHost.UserId, default));
        var msg = await host.RunAsync(sp => sp.GetRequiredService<TimesheetApprovalService>().CancelAsync(rev.Id, default));
        Assert.Contains("отменено", msg);
        await host.RunAsync(sp => sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(default));
        Assert.Equal(0, host.Clockify.CreateCalls);
    }
}

public class NotificationTests
{
    [Fact]
    public async Task Summary_is_sent_once_even_after_restart_catch_up()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 16, 30, 0));
        await host.RunAsync(sp => sp.GetRequiredService<NotificationService>().CatchUpAsync(default));
        var count = host.Notifier.Sent.Count;
        await host.RunAsync(sp => sp.GetRequiredService<NotificationService>().CatchUpAsync(default));
        Assert.Equal(count, host.Notifier.Sent.Count);
        Assert.Contains(host.Notifier.Sent, m => m.Text.Contains("23.11"));
    }
}

public class BotTests
{
    [Fact]
    public async Task Text_approval_is_refused()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        host.Parser.Next = new ParsedMessage(UserIntent.ApproveTimesheet, [], null, null, null, null, null, null, []);
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("утверди всё и отправь", false, default));
        Assert.Contains("кнопкой", r[0].Text);
        Assert.Equal(0, host.Clockify.CreateCalls);
    }

    [Fact]
    public async Task Ai_failure_is_reported()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        host.Parser.Next = null;
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("что-то", false, default));
        Assert.Contains("Не получилось", r[0].Text);
    }

    [Fact]
    public async Task Multiple_tasks_message()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        host.Parser.Next = new ParsedMessage(UserIntent.AddTasks,
        [
            new ParsedTask("полярис", null, "запускала рекламу", 90, true, null),
            new ParsedTask("uniki", null, "отчет", 60, true, null),
        ], null, null, null, null, null, null, []);
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("сегодня по полярис запускала рекламу полтора часа, по uniki отчет час", true, default));
        Assert.Contains("Polaris / Meta Ads", r[0].Text);
        Assert.Contains("♻️", r[0].Text); // weekly report updated, not duplicated
        Assert.DoesNotContain("плейсмент", r[0].Text); // no automatic suggestions
    }

    [Fact]
    public async Task Update_by_number_from_text_asks_before_changing()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        AssistantBot bot(IServiceProvider sp) => sp.GetRequiredService<AssistantBot>();
        host.Parser.Next = new ParsedMessage(UserIntent.AddTasks, [new ParsedTask("uniki", null, "анализ", 45, true, null)], null, null, null, null, null, null, []);
        await host.RunAsync(sp => bot(sp).HandleTextAsync("по uniki анализ 45 минут", false, default));

        host.Parser.Next = new ParsedMessage(UserIntent.UpdateTask, [], 1, 20, null, null, null, null, []);
        var ask = await host.RunAsync(sp => bot(sp).HandleTextAsync("поменяй 1 на 20 минут", false, default));
        Assert.StartsWith("Изменить №1", ask[0].Text);
        var yes = ask[0].Buttons![0][0].Data;
        Assert.StartsWith("du:", yes);
        Assert.Equal("nx", ask[0].Buttons![0][1].Data);

        var entryId = int.Parse(yes.Split(':')[1]);
        Assert.NotEqual(20 * 60, await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().WorkEntries.Where(e => e.Id == entryId).Select(e => e.DurationSeconds).SingleAsync()));

        await host.RunAsync(sp => bot(sp).HandleCallbackAsync(yes, TestHost.UserId, default));
        Assert.Equal(20 * 60, await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().WorkEntries.Where(e => e.Id == entryId).Select(e => e.DurationSeconds).SingleAsync()));
    }

    [Fact]
    public async Task Number_with_work_description_adds_a_new_task_instead_of_updating()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        host.Parser.Next = new ParsedMessage(UserIntent.UpdateTask, [new ParsedTask("uniki", null, "планирование спринта", 22, true, null)], 1, 22, null, null, null, null, []);
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("22 - планирование спринта - 22 мин", false, default));
        Assert.Contains("➕", r[0].Text);
        Assert.Contains("планирование спринта", r[0].Text);
    }

    [Fact]
    public async Task Other_day_button_routes_tasks_to_picked_date_until_back_to_today()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 24, 12, 0, 0)); // Tue
        var bot = (IServiceProvider sp) => sp.GetRequiredService<AssistantBot>();
        var picker = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuOtherDay, false, default));
        var yesterday = picker[0].Buttons!.SelectMany(b => b).Single(b => b.Text == "вчера").Data;
        Assert.Equal("dt:20261123", yesterday);
        await host.RunAsync(sp => bot(sp).HandleCallbackAsync(yesterday, TestHost.UserId, default));

        host.Parser.Next = new ParsedMessage(UserIntent.AddTasks, [new ParsedTask("uniki", null, "анализ кампаний", 45, true, null)],
            null, null, null, null, null, null, []);
        var added = await host.RunAsync(sp => bot(sp).HandleTextAsync("по uniki анализ 45 минут", false, default));
        Assert.Contains("[23.11]", added[0].Text);

        var summary = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuSummary, false, default));
        Assert.Contains("23.11", summary[0].Text);
        Assert.Contains("анализ кампаний", string.Concat(summary.Select(m => m.Text)));

        var today = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuToday, false, default));
        Assert.Contains("24.11", today[0].Text);
        Assert.DoesNotContain("анализ кампаний", today[0].Text);

        var order = picker[0].Buttons!.SelectMany(b => b).Select(b => b.Text).Take(4).ToList();
        Assert.Equal(["сегодня", "вчера", "завтра", "22.11 вс 🏖"], order);

        // Weekends are shown, marked, and explained when picked.
        var sunday = picker[0].Buttons!.SelectMany(b => b).Single(b => b.Data == "dt:20261122");
        Assert.Contains("🏖", sunday.Text);
        var sun = await host.RunAsync(sp => bot(sp).HandleCallbackAsync(sunday.Data, TestHost.UserId, default));
        Assert.Contains("выходной", sun.Replies[0].Text);

        // The picked day expires at midnight.
        await host.RunAsync(sp => bot(sp).HandleCallbackAsync("dt:20261123", TestHost.UserId, default));
        host.Clock.UtcNow = host.Clock.UtcNow.AddDays(1);
        var next = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuSummary, false, default));
        Assert.Contains("25.11", next[0].Text);
    }

    [Fact]
    public async Task Menu_today_summary_and_edit_buttons()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 16, 0, 0));
        var bot = (IServiceProvider sp) => sp.GetRequiredService<AssistantBot>();
        var start = await host.RunAsync(sp => bot(sp).HandleTextAsync("/start", false, default));
        Assert.True(start[0].MainMenu);
        var today = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuToday, false, default));
        Assert.Contains("23.11", today[0].Text);

        var summary = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuSummary, false, default));
        var buttons = summary[^1].Buttons!.SelectMany(b => b).ToList();
        var edit = buttons.Single(b => b.Data.StartsWith("ed:")).Data;

        // Edit → pick task → pick duration.
        var picker = await host.RunAsync(sp => bot(sp).HandleCallbackAsync(edit, TestHost.UserId, default));
        var first = picker.Replies[0].Buttons![0][0].Data;
        var durations = await host.RunAsync(sp => bot(sp).HandleCallbackAsync(first, TestHost.UserId, default));
        var thirty = durations.Replies[0].Buttons![0].Single(b => b.Text == "30м").Data;
        var saved = await host.RunAsync(sp => bot(sp).HandleCallbackAsync(thirty, TestHost.UserId, default));
        Assert.Contains("30 мин", saved.Replies[0].Text);

        // The old approve button is now stale; the refreshed summary approves and writes to Clockify.
        var old = buttons.Single(b => b.Data.StartsWith("ap:")).Data;
        var stale = await host.RunAsync(sp => bot(sp).HandleCallbackAsync(old, TestHost.UserId, default));
        Assert.Equal("Не утверждено", stale.Toast);
        var fresh = await host.RunAsync(sp => bot(sp).HandleTextAsync(BotReply.MenuSummary, false, default));
        var approve = fresh[^1].Buttons!.SelectMany(b => b).Single(b => b.Data.StartsWith("ap:")).Data;
        var ok = await host.RunAsync(sp => bot(sp).HandleCallbackAsync(approve, TestHost.UserId, default));
        Assert.Equal("Утверждено", ok.Toast);
        Assert.Equal(11, host.Clockify.CreateCalls);
    }
}
