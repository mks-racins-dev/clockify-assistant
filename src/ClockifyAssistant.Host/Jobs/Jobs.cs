using ClockifyAssistant.Application;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace ClockifyAssistant.Host.Jobs;

/// <summary>Base: one DI scope per execution, errors logged (Quartz retries on next trigger).</summary>
public abstract class ScopedJob(IServiceScopeFactory scopes, ILogger logger) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            await RunAsync(scope.ServiceProvider, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Job {Job} завершился с ошибкой", GetType().Name);
        }
    }

    protected abstract Task RunAsync(IServiceProvider sp, CancellationToken ct);
}

[DisallowConcurrentExecution]
public sealed class InitializeWorkDayJob(IServiceScopeFactory s, ILogger<InitializeWorkDayJob> l) : ScopedJob(s, l)
{
    protected override Task RunAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<NotificationService>().InitializeDayAsync(sp.GetRequiredService<TimeContext>().Today, ct);
}

[DisallowConcurrentExecution]
public sealed class DailySummaryJob(IServiceScopeFactory s, ILogger<DailySummaryJob> l) : ScopedJob(s, l)
{
    protected override Task RunAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<NotificationService>().SendDailySummaryAsync(sp.GetRequiredService<TimeContext>().Today, ct);
}

[DisallowConcurrentExecution]
public sealed class ApprovalReminderJob(IServiceScopeFactory s, ILogger<ApprovalReminderJob> l) : ScopedJob(s, l)
{
    protected override Task RunAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<NotificationService>().SendReminderAsync(sp.GetRequiredService<TimeContext>().Today, ct);
}

[DisallowConcurrentExecution]
public sealed class WeeklySummaryJob(IServiceScopeFactory s, ILogger<WeeklySummaryJob> l) : ScopedJob(s, l)
{
    protected override Task RunAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<NotificationService>().SendWeeklyAsync(sp.GetRequiredService<TimeContext>().Today, ct);
}

[DisallowConcurrentExecution]
public sealed class RefreshClockifyCatalogJob(IServiceScopeFactory s, ILogger<RefreshClockifyCatalogJob> l) : ScopedJob(s, l)
{
    protected override async Task RunAsync(IServiceProvider sp, CancellationToken ct)
    {
        if (sp.GetRequiredService<IClockifyApi>().IsConfigured) await sp.GetRequiredService<ClockifyCatalogService>().RefreshAsync(ct);
    }
}

[DisallowConcurrentExecution]
public sealed class RetryClockifySyncJob(IServiceScopeFactory s, ILogger<RetryClockifySyncJob> l) : ScopedJob(s, l)
{
    protected override Task RunAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(ct);
}

[DisallowConcurrentExecution]
public sealed class CleanupJob(IServiceScopeFactory s, ILogger<CleanupJob> l) : ScopedJob(s, l)
{
    protected override async Task RunAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<IAppDbContext>();
        var now = sp.GetRequiredService<IClock>().UtcNow;
        var messages = now.AddDays(-90);
        var logs = now.AddDays(-365);
        await db.IncomingMessages.Where(m => m.ReceivedUtc < messages).ExecuteDeleteAsync(ct);
        await db.SyncLogs.Where(m => m.CreatedUtc < logs).ExecuteDeleteAsync(ct);
        await db.PendingActions.Where(p => p.CreatedUtc < messages).ExecuteDeleteAsync(ct);
    }
}

/// <summary>UC-26 / catch-up at start: delivers missed notifications for today (each at most once).</summary>
public sealed class StartupCatchUpService(IServiceScopeFactory scopes, ILogger<StartupCatchUpService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            if (scope.ServiceProvider.GetRequiredService<IClockifyApi>().IsConfigured)
            {
                var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
                if (!await db.Projects.AnyAsync(ct)) await scope.ServiceProvider.GetRequiredService<ClockifyCatalogService>().RefreshAsync(ct);
            }
            await scope.ServiceProvider.GetRequiredService<NotificationService>().CatchUpAsync(ct);
            await scope.ServiceProvider.GetRequiredService<ClockifySyncService>().ProcessPendingAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Catch-up при старте не выполнен");
        }
    }
}
