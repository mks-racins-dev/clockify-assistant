using ClockifyAssistant.Application;
using ClockifyAssistant.Host.Jobs;
using ClockifyAssistant.Host.Telegram;
using ClockifyAssistant.Infrastructure;
using ClockifyAssistant.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Quartz;
using Telegram.Bot;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });

builder.Services.AddApplication().AddInfrastructure(cfg);

var token = cfg["TELEGRAM_BOT_TOKEN"];
var migrateOnly = args.Contains("migrate");
if (migrateOnly)
{
    builder.Services.AddScoped<INotifier, NullNotifier>();
}
else
{
    if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("TELEGRAM_BOT_TOKEN не задан");
    if (!long.TryParse(cfg["ALLOWED_TELEGRAM_USER_ID"], out _)) throw new InvalidOperationException("ALLOWED_TELEGRAM_USER_ID не задан");

    builder.Services.AddHttpClient("telegram").AddTypedClient<ITelegramBotClient>(http => new TelegramBotClient(token, http));
    builder.Services.AddScoped<INotifier, TelegramNotifier>();
    builder.Services.AddScoped<TelegramUpdateHandler>();
    builder.Services.AddHostedService<TelegramPollingService>();
    builder.Services.AddHostedService<StartupCatchUpService>();

    var tz = TimeZoneInfo.FindSystemTimeZoneById(cfg["App:TimeZone"] ?? "Europe/Riga");
    builder.Services.AddQuartz(q =>
    {
        void Cron<T>(string cron) where T : IJob
        {
            var key = new JobKey(typeof(T).Name);
            q.AddJob<T>(j => j.WithIdentity(key));
            // Default (smart) misfire policy fires once; missed runs across restarts are covered by StartupCatchUpService.
            q.AddTrigger(t => t.ForJob(key).WithIdentity(key.Name + "-trigger").WithCronSchedule(cron, c => c.InTimeZone(tz)));
        }
        Cron<InitializeWorkDayJob>(cfg["Schedule:Init"] ?? "0 0 8 ? * MON-FRI");
        Cron<DailySummaryJob>(cfg["Schedule:Summary"] ?? "0 0 16 ? * MON-FRI");
        Cron<ApprovalReminderJob>(cfg["Schedule:Reminder"] ?? "0 0 18 ? * MON-FRI");
        Cron<WeeklySummaryJob>(cfg["Schedule:Weekly"] ?? "0 0 18 ? * FRI");
        Cron<RefreshClockifyCatalogJob>(cfg["Schedule:Catalog"] ?? "0 30 7 * * ?");
        Cron<RetryClockifySyncJob>(cfg["Schedule:Retry"] ?? "0 0/5 * * * ?");
        Cron<CleanupJob>(cfg["Schedule:Cleanup"] ?? "0 0 3 ? * SUN");
    });
    builder.Services.AddQuartzHostedService(o => { o.WaitForJobsToComplete = true; });
}

builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database");
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(port)) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();

// Migrations are a controlled step: `dotnet ClockifyAssistant.Host.dll migrate`, or RUN_MIGRATIONS=true at start.
if (migrateOnly || string.Equals(cfg["RUN_MIGRATIONS"], "true", StringComparison.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
    await DataSeeder.SeedAsync(db, CancellationToken.None);
    app.Logger.LogInformation("Миграции применены");
    if (migrateOnly) return;
}

app.MapHealthChecks("/health");
app.MapGet("/", () => "Clockify Assistant is running");
await app.RunAsync();

internal sealed class NullNotifier : INotifier
{
    public Task<long?> SendAsync(BotReply reply, CancellationToken ct) => Task.FromResult<long?>(null);
}
