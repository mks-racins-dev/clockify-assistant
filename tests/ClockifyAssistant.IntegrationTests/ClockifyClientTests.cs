using ClockifyAssistant.Application;
using ClockifyAssistant.Infrastructure.Clockify;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace ClockifyAssistant.IntegrationTests;

public sealed class ClockifyClientTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();

    private ClockifyApiClient Client(int pageSize = 2) => new(
        new HttpClient { BaseAddress = new Uri(_server.Url + "/api/v1/") },
        Options.Create(new ClockifyOptions { ApiKey = "test-key", PageSize = pageSize }),
        NullLogger<ClockifyApiClient>.Instance);

    [Fact]
    public async Task Sends_api_key_and_reads_user()
    {
        _server.Given(Request.Create().WithPath("/api/v1/user").WithHeader("X-Api-Key", "test-key").UsingGet())
            .RespondWith(Response.Create().WithBodyAsJson(new { id = "u1", name = "Test", activeWorkspace = "ws1", defaultWorkspace = "ws1" }));
        var u = await Client().GetCurrentUserAsync(default);
        Assert.Equal("ws1", u.ActiveWorkspace);
    }

    [Fact]
    public async Task Follows_pagination()
    {
        var path = "/api/v1/workspaces/ws1/projects";
        _server.Given(Request.Create().WithPath(path).WithParam("page", "1").UsingGet())
            .RespondWith(Response.Create().WithBodyAsJson(new[] { P("a"), P("b") }));
        _server.Given(Request.Create().WithPath(path).WithParam("page", "2").UsingGet())
            .RespondWith(Response.Create().WithBodyAsJson(new[] { P("c") }));
        var list = await Client().GetProjectsAsync("ws1", default);
        Assert.Equal(["a", "b", "c"], list.Select(p => p.Id));
    }

    [Fact]
    public async Task Rate_limit_carries_retry_after()
    {
        _server.Given(Request.Create().WithPath("/api/v1/user").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(429).WithHeader("Retry-After", "7"));
        var ex = await Assert.ThrowsAsync<ClockifyApiException>(() => Client().GetCurrentUserAsync(default));
        Assert.True(ex.IsTransient);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Fact]
    public async Task Unauthorized_is_auth_error_and_404_entry_is_null()
    {
        _server.Given(Request.Create().WithPath("/api/v1/user").UsingGet()).RespondWith(Response.Create().WithStatusCode(401));
        _server.Given(Request.Create().WithPath("/api/v1/workspaces/ws1/time-entries/x").UsingGet()).RespondWith(Response.Create().WithStatusCode(404));
        var ex = await Assert.ThrowsAsync<ClockifyApiException>(() => Client().GetCurrentUserAsync(default));
        Assert.True(ex.IsAuth);
        Assert.Null(await Client().GetTimeEntryAsync("ws1", "x", default));
    }

    [Fact]
    public async Task Creates_time_entry_with_utc_interval()
    {
        _server.Given(Request.Create().WithPath("/api/v1/workspaces/ws1/time-entries").UsingPost()
                .WithBody(b => b!.Contains("\"start\":\"2026-11-23T06:00:00Z\"") && b.Contains("\"projectId\":\"p1\"")))
            .RespondWith(Response.Create().WithStatusCode(201).WithBodyAsJson(new
            {
                id = "e1", description = "x", projectId = "p1", billable = true,
                timeInterval = new { start = "2026-11-23T06:00:00Z", end = "2026-11-23T07:00:00Z" },
            }));
        var start = new DateTime(2026, 11, 23, 6, 0, 0, DateTimeKind.Utc);
        var e = await Client().CreateTimeEntryAsync("ws1", new(start, start.AddHours(1), "x", "p1", null, true), default);
        Assert.Equal("e1", e.Id);
        Assert.Equal(start, e.Start);
    }

    private static object P(string id) => new { id, name = id, clientId = "c", clientName = "C", billable = false, archived = false };

    public void Dispose() => _server.Stop();
}
