using ClockifyAssistant.Application;
using ClockifyAssistant.Infrastructure.Clockify;
using ClockifyAssistant.Infrastructure.OpenAi;
using ClockifyAssistant.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ClockifyAssistant.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection s)
    {
        s.AddSingleton<IClock, SystemClock>();
        s.AddScoped<TimeContext>();
        s.AddScoped<ProjectResolver>();
        s.AddScoped<ClockifyCatalogService>();
        s.AddScoped<WorkDayService>();
        s.AddScoped<WorkEntryService>();
        s.AddScoped<TaskSuggestionService>();
        s.AddScoped<TimesheetGenerator>();
        s.AddScoped<TimesheetApprovalService>();
        s.AddScoped<ClockifySyncService>();
        s.AddScoped<NotificationService>();
        s.AddScoped<AssistantBot>();
        return s;
    }

    /// <summary>Binds flat environment variables (Railway Variables / User Secrets) to options.</summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection s, IConfiguration cfg)
    {
        s.Configure<AppOptions>(o =>
        {
            cfg.GetSection("App").Bind(o);
            if (long.TryParse(cfg["ALLOWED_TELEGRAM_USER_ID"], out var uid)) o.AllowedTelegramUserId = uid;
            o.ClockifyWorkspaceId = Env(cfg, "CLOCKIFY_WORKSPACE_ID") ?? NullIfEmpty(o.ClockifyWorkspaceId);
        });
        s.Configure<ClockifyOptions>(o =>
        {
            cfg.GetSection("Clockify").Bind(o);
            o.ApiKey = Env(cfg, "CLOCKIFY_API_KEY") ?? o.ApiKey;
            o.BaseUrl = Env(cfg, "CLOCKIFY_BASE_URL") ?? o.BaseUrl;
            if (!o.BaseUrl.EndsWith('/')) o.BaseUrl += "/";
        });
        s.Configure<OpenAiOptions>(o =>
        {
            cfg.GetSection("OpenAI").Bind(o);
            o.ApiKey = Env(cfg, "OPENAI_API_KEY") ?? o.ApiKey;
            o.Model = Env(cfg, "OPENAI_MODEL") ?? o.Model;
            o.TranscribeModel = Env(cfg, "OPENAI_TRANSCRIBE_MODEL") ?? o.TranscribeModel;
        });

        var cs = cfg.GetConnectionString("Database") ?? cfg["DATABASE_URL"]
                 ?? throw new InvalidOperationException("ConnectionStrings__Database не задан");
        s.AddDbContext<AppDbContext>(o => o.UseNpgsql(ToNpgsql(cs)));
        s.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());

        s.AddHttpClient<IClockifyApi, ClockifyApiClient>((sp, c) =>
        {
            c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<ClockifyOptions>>().Value.BaseUrl);
            c.Timeout = TimeSpan.FromSeconds(30);
        });
        s.AddHttpClient<OpenAiService>((sp, c) =>
        {
            c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<OpenAiOptions>>().Value.BaseUrl);
            c.Timeout = TimeSpan.FromSeconds(90);
        });
        s.AddScoped<IUserIntentParser>(sp => sp.GetRequiredService<OpenAiService>());
        s.AddScoped<IVoiceTranscriptionService>(sp => sp.GetRequiredService<OpenAiService>());
        return s;
    }

    /// <summary>Empty variables (e.g. "CLOCKIFY_WORKSPACE_ID=" in .env) mean "not set".</summary>
    private static string? Env(IConfiguration cfg, string key) => NullIfEmpty(cfg[key]);

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Accepts both Npgsql format and postgres:// URLs (Railway provides DATABASE_URL as a URL).</summary>
    public static string ToNpgsql(string cs)
    {
        if (!cs.StartsWith("postgres://") && !cs.StartsWith("postgresql://")) return cs;
        var uri = new Uri(cs);
        var userInfo = uri.UserInfo.Split(':', 2);
        return $"Host={uri.Host};Port={(uri.Port > 0 ? uri.Port : 5432)};Database={uri.AbsolutePath.TrimStart('/')};" +
               $"Username={Uri.UnescapeDataString(userInfo[0])};Password={(userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "")}";
    }
}
