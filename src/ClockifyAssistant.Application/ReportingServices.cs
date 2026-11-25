using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClockifyAssistant.Application;

/// <summary>Daily routine: create the day with recurring tasks, send the 16:00 summary once.</summary>
public sealed class NotificationService(
    IAppDbContext db, TimeContext time, WorkDayService days, TimesheetGenerator generator,
    ClockifyCatalogService catalog, INotifier notifier, ILogger<NotificationService> log)
{
    /// <summary>Silently creates today's day with recurring tasks (no message).</summary>
    public async Task InitializeDayAsync(DateOnly date, CancellationToken ct)
    {
        if ((await days.GetRuleAsync(date, ct)).IsWorking) await days.EnsureDayAsync(date, ct);
    }

    /// <summary>Sends the daily summary at most once per date (survives restarts).</summary>
    public async Task SendDailySummaryAsync(DateOnly date, CancellationToken ct)
    {
        if (!(await days.GetRuleAsync(date, ct)).IsWorking) return;
        // Until the user has written /start the chat is unknown: do not mark anything as delivered.
        if ((await catalog.GetSettingsAsync(ct)).TelegramChatId is null) return;
        var key = $"summary:{date:yyyyMMdd}";
        if (await db.Notifications.AnyAsync(n => n.Key == key, ct)) return;

        var result = await generator.GenerateAsync(date, createRevision: true, ct);
        db.Notifications.Add(new NotificationLog { Key = key, SentUtc = time.NowUtc });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return; // sent concurrently
        }
        foreach (var m in result.Messages) await notifier.SendAsync(m, ct);
        log.LogInformation("Сводка за {Date} отправлена", date);
    }

    /// <summary>After a restart (or the first /start): send today's summary if 16:00 has passed and it wasn't sent.</summary>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        var settings = await catalog.GetSettingsAsync(ct);
        var now = TimeOnly.FromDateTime(time.NowLocal);
        if (now >= settings.WorkStart) await InitializeDayAsync(time.Today, ct);
        if (now >= settings.SummaryTime) await SendDailySummaryAsync(time.Today, ct);
    }
}
