using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using ClockifyAssistant.Infrastructure;
using ClockifyAssistant.Infrastructure.Clockify;
using ClockifyAssistant.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace ClockifyAssistant.IntegrationTests;

internal sealed class FixedClock(DateTime utc) : IClock { public DateTime UtcNow => utc; }

internal sealed class CapturingNotifier : INotifier
{
    public List<string> Sent { get; } = [];
    public Task<long?> SendAsync(BotReply reply, CancellationToken ct) { lock (Sent) Sent.Add(reply.Text); return Task.FromResult<long?>(1); }
}

internal sealed class ScriptedParser(ParsedMessage message) : IUserIntentParser
{
    public bool IsConfigured => true;
    public Task<ParsedMessage> ParseAsync(string text, ParseContext context, CancellationToken ct) => Task.FromResult(message);
}

/// <summary>
/// Real PostgreSQL (Testcontainers) + Clockify over HTTP (WireMock): migrations, constraints, concurrent approval,
/// and the end-to-end flow message → draft → summary → approve → Clockify POST → reconciliation.
/// </summary>
public sealed class PostgresFlowTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
    private readonly WireMockServer _clockify = WireMockServer.Start();
    private readonly List<object> _created = [];
    private ServiceProvider _sp = null!;
    private readonly CapturingNotifier _notifier = new();
    private static readonly DateOnly Monday = new(2026, 11, 23);

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        StubClockify();

        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Riga");
        var now = TimeZoneInfo.ConvertTimeToUtc(Monday.ToDateTime(new TimeOnly(16, 0)), tz);
        var s = new ServiceCollection();
        s.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        s.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        s.AddApplication();
        s.Configure<AppOptions>(o => o.AllowedTelegramUserId = 42);
        s.Configure<ClockifyOptions>(o => { o.ApiKey = "k"; o.BaseUrl = _clockify.Url + "/api/v1/"; });
        s.AddDbContext<AppDbContext>(o => o.UseNpgsql(_pg.GetConnectionString()));
        s.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        s.AddHttpClient<IClockifyApi, ClockifyApiClient>(c => c.BaseAddress = new Uri(_clockify.Url + "/api/v1/"));
        s.AddSingleton<IClock>(new FixedClock(now));
        s.AddSingleton<INotifier>(_notifier);
        s.AddSingleton<IUserIntentParser>(new ScriptedParser(new ParsedMessage(UserIntent.AddTasks,
            [new ParsedTask("полярис", null, "запуск рекламной кампании", 90, true, null)], null, null, null, null, null, null, [])));
        _sp = s.BuildServiceProvider();

        await using var scope = _sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        await DataSeeder.SeedAsync(db, default);
        await scope.ServiceProvider.GetRequiredService<ClockifyCatalogService>().RefreshAsync(default);
    }

    private void StubClockify()
    {
        _clockify.Given(Request.Create().WithPath("/api/v1/user").UsingGet())
            .RespondWith(Response.Create().WithBodyAsJson(new { id = "u1", name = "T", activeWorkspace = "ws1" }));
        var clients = new[] { "Plateform", "East101", "Polaris", "Hungry Angry", "Uniki", "Eiropas Apavi LV", "22Games" };
        var projects = clients.Select((c, i) => new { id = $"p{i}", name = "Meta Ads", clientId = $"c{i}", clientName = c, billable = true, archived = false })
            .Append(new { id = "pint", name = "Process Organization", clientId = "ci", clientName = DataSeeder.Internal, billable = false, archived = false })
            .Append(new { id = "pext", name = "SMM Ads Team Meet", clientId = "ce", clientName = DataSeeder.External, billable = false, archived = false })
            .Append(new { id = "pwp", name = "Work plan and communications", clientId = "ce", clientName = DataSeeder.External, billable = false, archived = false })
            .ToArray();
        _clockify.Given(Request.Create().WithPath("/api/v1/workspaces/ws1/projects").UsingGet()).RespondWith(Response.Create().WithBodyAsJson(projects));
        _clockify.Given(Request.Create().WithPath("/api/v1/workspaces/ws1/clients").UsingGet()).RespondWith(Response.Create().WithBodyAsJson(Array.Empty<object>()));
        _clockify.Given(Request.Create().WithPath(new WireMock.Matchers.WildcardMatcher("/api/v1/workspaces/ws1/projects/*/tasks")).UsingGet())
            .RespondWith(Response.Create().WithBodyAsJson(Array.Empty<object>()));
        // Time entries list reflects what was created (for reconciliation and verification).
        _clockify.Given(Request.Create().WithPath("/api/v1/workspaces/ws1/user/u1/time-entries").UsingGet())
            .RespondWith(Response.Create().WithCallback(_ => new WireMock.ResponseMessage
            {
                StatusCode = 200,
                BodyData = new WireMock.Util.BodyData { BodyAsJson = _created.ToArray(), DetectedBodyType = WireMock.Types.BodyType.Json },
            }));
        _clockify.Given(Request.Create().WithPath("/api/v1/workspaces/ws1/time-entries").UsingPost())
            .RespondWith(Response.Create().WithCallback(req =>
            {
                var body = System.Text.Json.JsonDocument.Parse(req.Body!).RootElement;
                var entry = new
                {
                    id = Guid.NewGuid().ToString("N"), description = body.GetProperty("description").GetString(),
                    projectId = body.GetProperty("projectId").GetString(), billable = body.GetProperty("billable").GetBoolean(),
                    timeInterval = new { start = body.GetProperty("start").GetString(), end = body.GetProperty("end").GetString() },
                };
                lock (_created) _created.Add(entry);
                return new WireMock.ResponseMessage
                {
                    StatusCode = 201,
                    BodyData = new WireMock.Util.BodyData { BodyAsJson = entry, DetectedBodyType = WireMock.Types.BodyType.Json },
                };
            }));
    }

    private async Task<T> Run<T>(Func<IServiceProvider, Task<T>> f)
    {
        await using var scope = _sp.CreateAsyncScope();
        return await f(scope.ServiceProvider);
    }

    [Fact]
    public async Task End_to_end_message_to_clockify()
    {
        var replies = await Run(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync("сегодня по полярис запускала рекламу полтора часа", false, default));
        Assert.Contains("Polaris / Meta Ads", replies[0].Text);

        var summary = await Run(sp => sp.GetRequiredService<AssistantBot>().HandleTextAsync(BotReply.MenuSummary, false, default));
        var approve = summary[^1].Buttons!.SelectMany(r => r).Single(b => b.Data.StartsWith("ap:")).Data;

        var outcome = await Run(sp => sp.GetRequiredService<AssistantBot>().HandleCallbackAsync(approve, 42, default));
        Assert.Equal("Утверждено", outcome.Toast);
        Assert.Equal(12, _created.Count); // 10 daily + Monday weekly report + campaign launch (suggestions are not sent)
        Assert.Contains(_notifier.Sent, t => t.Contains("Сверка с Clockify: всё на месте"));

        // Pressing the same button again (duplicate callback) creates nothing new.
        await Run(sp => sp.GetRequiredService<AssistantBot>().HandleCallbackAsync(approve, 42, default));
        Assert.Equal(12, _created.Count);

        var status = await Run(sp => sp.GetRequiredService<AppDbContext>().WorkDays.Where(d => d.Date == Monday).Select(d => d.Status).FirstAsync());
        Assert.Equal(WorkDayStatus.Synced, status);
    }

    [Fact]
    public async Task Concurrent_approval_creates_operations_once()
    {
        var other = new DateOnly(2026, 11, 20);
        await Run(sp => sp.GetRequiredService<WorkEntryService>().AddAsync(new AddTaskInput(other, "Uniki", null, "анализ", 30, true, EntrySource.UserText), default));
        var rev = (await Run(sp => sp.GetRequiredService<TimesheetGenerator>().GenerateAsync(other, true, default))).Revision!;

        var tasks = Enumerable.Range(0, 5).Select(_ => Run(sp =>
            sp.GetRequiredService<TimesheetApprovalService>().ApproveAsync(rev.Id, rev.PayloadHash[..8], 42, default))).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Single(results, r => r.Approved);

        var ops = await Run(sp => sp.GetRequiredService<AppDbContext>().Outbox.CountAsync(o => o.RevisionId == rev.Id));
        Assert.Equal(rev.Entries.Count(e => e.Operation is not null), ops);
    }

    [Fact]
    public async Task Duplicate_update_id_is_rejected_by_database()
    {
        await Run(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            db.IncomingMessages.Add(new IncomingMessage { UpdateId = 777, Kind = "Message", ReceivedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return 0;
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => Run(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            db.IncomingMessages.Add(new IncomingMessage { UpdateId = 777, Kind = "Message", ReceivedUtc = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        }));
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        _clockify.Stop();
        await _pg.DisposeAsync();
    }
}
