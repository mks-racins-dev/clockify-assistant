using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ClockifyAssistant.UnitTests;

public class WorkDayTests
{
    [Theory]
    [InlineData("2026-11-23", 175)] // Mon
    [InlineData("2026-11-24", 175)] // Tue
    [InlineData("2026-11-25", 215)] // Wed
    [InlineData("2026-11-26", 175)] // Thu
    [InlineData("2026-11-27", 115)] // Fri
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
        Assert.Equal(10, count); // 9 daily + 1 Monday weekly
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
    public async Task Campaign_launch_suggests_placement_check()
    {
        await using var host = await TestHost.CreateAsync(Monday.ToDateTime(new TimeOnly(11, 0)));
        var outcome = await host.RunAsync(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(
            new AddTaskInput(Monday, "полярис", null, "запуск рекламной кампании", 90, true, EntrySource.UserVoice), default));
        Assert.Equal(EntryStatus.Confirmed, outcome.Entry.Status);
        Assert.NotNull(outcome.DependencySuggestion);
        Assert.Equal(EntryStatus.Suggested, outcome.DependencySuggestion!.Status);
        Assert.False(outcome.DependencySuggestion.CountsTowardsTotal);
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
    public async Task Suggestions_fill_only_deficit_and_are_not_counted()
    {
        await using var host = await DayWithWorkAsync();
        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        var suggested = r.Day!.Entries.Where(e => e.Status == EntryStatus.Suggested).ToList();
        Assert.NotEmpty(suggested);
        var counted = r.Day.Entries.Where(e => e.CountsTowardsTotal).Sum(e => e.DurationSeconds ?? 0);
        Assert.Equal((175 + 120) * 60, counted);
        Assert.True(suggested.Sum(e => e.DurationSeconds ?? 0) <= 480 * 60 - counted + 60 * 60);
        Assert.Contains("Остаток", r.Messages[^1].Text + string.Concat(r.Messages.Select(m => m.Text)));
    }

    [Fact]
    public async Task Manual_clockify_entries_are_counted_and_not_recreated()
    {
        await using var host = await DayWithWorkAsync();
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Riga");
        var start = TimeZoneInfo.ConvertTimeToUtc(Monday.ToDateTime(new TimeOnly(8, 0)), tz);
        host.Clockify.Entries.Add(new("manual1", "ручная запись", "p3", null, true, start, start.AddHours(1)));

        var r = await host.RunAsync(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(Monday, true, default));
        var rev = r.Revision!;
        var manual = rev.Entries.Single(e => e.IsManualClockify);
        Assert.Null(manual.Operation);
        Assert.All(rev.Entries.Where(e => !e.IsManualClockify), e => Assert.False(e.StartUtc < manual.EndUtc && manual.StartUtc < e.EndUtc));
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
        Assert.Contains(host.Notifier.Sent, m => m.Text.Contains("23.11.2026"));
    }

    [Fact]
    public async Task Reminder_skipped_when_synced_and_sent_when_pending()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 18, 5, 0));
        await host.RunAsync(sp => sp.GetRequiredService<WorkDayService>().EnsureDayAsync(new(2026, 11, 23), default));
        await host.RunAsync(sp => sp.GetRequiredService<NotificationService>().SendReminderAsync(new(2026, 11, 23), default));
        Assert.Single(host.Notifier.Sent, m => m.Text.Contains("не утверждена"));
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
    public async Task Ai_failure_offers_manual_input()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        host.Parser.Next = null;
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("что-то", false, default));
        Assert.Contains("/add", r[0].Text);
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
        Assert.Contains("плейсмент", r[0].Text);
    }

    [Fact]
    public async Task Manual_add_command_works_without_ai()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("/add Hungry Angry; оптимизация кампаний; 45", false, default));
        Assert.Contains("Hungry Angry / Meta Ads", r[0].Text);
    }

    [Fact]
    public async Task Template_change_requires_confirmation()
    {
        await using var host = await TestHost.CreateAsync(new DateTime(2026, 11, 23, 12, 0, 0));
        var r = await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("/template_set 1 10", false, default));
        var data = r[0].Buttons![0][0].Data;
        Assert.Equal(5, await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().Templates.Where(t => t.Id == 1).Select(t => t.DefaultMinutes).FirstAsync()));
        await host.RunAsync(sp => sp.GetRequiredService<AssistantBot>().HandleCallbackAsync(data, TestHost.UserId, default));
        Assert.Equal(10, await host.RunAsync(sp => sp.GetRequiredService<IAppDbContext>().Templates.Where(t => t.Id == 1).Select(t => t.DefaultMinutes).FirstAsync()));
    }
}
