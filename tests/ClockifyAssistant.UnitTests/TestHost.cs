using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using ClockifyAssistant.Infrastructure;
using ClockifyAssistant.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClockifyAssistant.UnitTests;

public sealed class FakeClock(DateTime utc) : IClock
{
    public DateTime UtcNow { get; set; } = utc;
}

public sealed class FakeNotifier : INotifier
{
    public List<BotReply> Sent { get; } = [];
    public Task<long?> SendAsync(BotReply reply, CancellationToken ct) { Sent.Add(reply); return Task.FromResult<long?>(Sent.Count); }
}

public sealed class FakeParser : IUserIntentParser
{
    public ParsedMessage? Next { get; set; }
    public bool IsConfigured => true;
    public Task<ParsedMessage> ParseAsync(string text, ParseContext context, CancellationToken ct) =>
        Task.FromResult(Next ?? throw new InvalidOperationException("AI down"));
}

/// <summary>In-memory Clockify with failure injection.</summary>
public sealed class FakeClockify : IClockifyApi
{
    public List<ClockifyProjectDto> Projects { get; } = [];
    public List<ClockifyTimeEntryDto> Entries { get; } = [];
    public int CreateCalls { get; private set; }
    /// <summary>Next create succeeds on the server but the response is lost (timeout).</summary>
    public bool LoseNextCreateResponse { get; set; }
    public int FailNextWithStatus { get; set; }
    public bool IsConfigured => true;

    public Task<ClockifyUser> GetCurrentUserAsync(CancellationToken ct) => Task.FromResult(new ClockifyUser("u1", "Test", "ws1", "ws1"));
    public Task<IReadOnlyList<ClockifyWorkspaceDto>> GetWorkspacesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ClockifyWorkspaceDto>>([new("ws1", "WS")]);
    public Task<IReadOnlyList<ClockifyClientDto>> GetClientsAsync(string ws, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ClockifyClientDto>>(Projects.Where(p => p.ClientId != null).Select(p => new ClockifyClientDto(p.ClientId!, p.ClientName!, false)).DistinctBy(c => c.Id).ToList());
    public Task<IReadOnlyList<ClockifyProjectDto>> GetProjectsAsync(string ws, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClockifyProjectDto>>(Projects);
    public Task<IReadOnlyList<ClockifyTaskDto>> GetTasksAsync(string ws, string projectId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClockifyTaskDto>>([]);

    public Task<IReadOnlyList<ClockifyTimeEntryDto>> GetTimeEntriesAsync(string ws, string userId, DateTime s, DateTime e, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ClockifyTimeEntryDto>>(Entries.Where(x => x.Start < e && (x.End ?? DateTime.MaxValue) > s).ToList());

    public Task<ClockifyTimeEntryDto?> GetTimeEntryAsync(string ws, string id, CancellationToken ct) => Task.FromResult(Entries.FirstOrDefault(x => x.Id == id));

    public Task<ClockifyTimeEntryDto> CreateTimeEntryAsync(string ws, ClockifyTimeEntryRequest r, CancellationToken ct)
    {
        Throw();
        CreateCalls++;
        var e = new ClockifyTimeEntryDto(Guid.NewGuid().ToString("N"), r.Description, r.ProjectId, r.TaskId, r.Billable, r.Start, r.End);
        Entries.Add(e);
        if (LoseNextCreateResponse) { LoseNextCreateResponse = false; throw new ClockifyApiException(0, "timeout"); }
        return Task.FromResult(e);
    }

    public Task<ClockifyTimeEntryDto> UpdateTimeEntryAsync(string ws, string id, ClockifyTimeEntryRequest r, CancellationToken ct)
    {
        Throw();
        Entries.RemoveAll(x => x.Id == id);
        var e = new ClockifyTimeEntryDto(id, r.Description, r.ProjectId, r.TaskId, r.Billable, r.Start, r.End);
        Entries.Add(e);
        return Task.FromResult(e);
    }

    public Task DeleteTimeEntryAsync(string ws, string id, CancellationToken ct)
    {
        Throw();
        Entries.RemoveAll(x => x.Id == id);
        return Task.CompletedTask;
    }

    private void Throw()
    {
        if (FailNextWithStatus == 0) return;
        var s = FailNextWithStatus;
        FailNextWithStatus = 0;
        throw new ClockifyApiException(s, "injected", s == 429 ? TimeSpan.FromSeconds(30) : null);
    }

    public static FakeClockify WithDefaultCatalog()
    {
        var f = new FakeClockify();
        var i = 0;
        foreach (var c in new[] { "Plateform", "East101", "Polaris", "Hungry Angry", "Uniki", "Eiropas Apavi LV", "22Games" })
            f.Projects.Add(new($"p{++i}", "Meta Ads", $"c{i}", c, true, false));
        f.Projects.Add(new("pint", "Process Organization", "cint", DataSeeder.Internal, false, false));
        f.Projects.Add(new("pext", "SMM Ads Team Meet", "cext", DataSeeder.External, false, false));
        f.Projects.Add(new("pext3", "Work plan and communications", "cext", DataSeeder.External, false, false));
        f.Projects.Add(new("pext2", "Other", "cext", DataSeeder.External, false, false));
        return f;
    }
}

public sealed class TestHost : IAsyncDisposable
{
    public ServiceProvider Services { get; }
    public FakeClock Clock { get; }
    public FakeClockify Clockify { get; }
    public FakeNotifier Notifier { get; } = new();
    public FakeParser Parser { get; } = new();
    public const long UserId = 42;

    private TestHost(DateTime utcNow, FakeClockify clockify)
    {
        Clock = new FakeClock(utcNow);
        Clockify = clockify;
        var s = new ServiceCollection();
        s.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        s.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        s.AddApplication();
        s.Configure<AppOptions>(o => o.AllowedTelegramUserId = UserId);
        var dbName = Guid.NewGuid().ToString();
        s.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        s.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        s.AddSingleton<IClock>(Clock);
        s.AddSingleton<IClockifyApi>(Clockify);
        s.AddSingleton<INotifier>(Notifier);
        s.AddSingleton<IUserIntentParser>(Parser);
        Services = s.BuildServiceProvider();
    }

    /// <summary>Local Riga time → host with seeded templates and refreshed catalog.</summary>
    public static async Task<TestHost> CreateAsync(DateTime rigaLocal, FakeClockify? clockify = null)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Riga");
        var host = new TestHost(TimeZoneInfo.ConvertTimeToUtc(rigaLocal, tz), clockify ?? FakeClockify.WithDefaultCatalog());
        await host.RunAsync(async sp =>
        {
            await DataSeeder.SeedAsync(sp.GetRequiredService<IAppDbContext>(), default);
            await sp.GetRequiredService<ClockifyCatalogService>().RefreshAsync(default);
            (await sp.GetRequiredService<ClockifyCatalogService>().GetSettingsAsync(default)).TelegramChatId = 1;
            await sp.GetRequiredService<IAppDbContext>().SaveChangesAsync();
        });
        return host;
    }

    public async Task RunAsync(Func<IServiceProvider, Task> action)
    {
        await using var scope = Services.CreateAsyncScope();
        await action(scope.ServiceProvider);
    }

    public async Task<T> RunAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public ValueTask DisposeAsync() => Services.DisposeAsync();
}
