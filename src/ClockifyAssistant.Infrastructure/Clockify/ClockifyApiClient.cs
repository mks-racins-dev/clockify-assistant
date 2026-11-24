using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClockifyAssistant.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClockifyAssistant.Infrastructure.Clockify;

public sealed class ClockifyOptions
{
    public string? ApiKey { get; set; }
    /// <summary>Regional endpoints differ (e.g. https://euc1.clockify.me/api/v1) — check your account region.</summary>
    public string BaseUrl { get; set; } = "https://api.clockify.me/api/v1/";
    public int PageSize { get; set; } = 200;
}

/// <summary>Typed HttpClient for Clockify REST API v1. Maps HTTP failures to <see cref="ClockifyApiException"/>.</summary>
public sealed class ClockifyApiClient(HttpClient http, IOptions<ClockifyOptions> options, ILogger<ClockifyApiClient> log) : IClockifyApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.ApiKey);

    public async Task<ClockifyUser> GetCurrentUserAsync(CancellationToken ct)
    {
        var u = await SendAsync<UserDto>(HttpMethod.Get, "user", null, ct);
        return new ClockifyUser(u!.Id, u.Name ?? u.Email ?? u.Id, u.ActiveWorkspace, u.DefaultWorkspace);
    }

    public async Task<IReadOnlyList<ClockifyWorkspaceDto>> GetWorkspacesAsync(CancellationToken ct) =>
        (await SendAsync<List<WorkspaceDto>>(HttpMethod.Get, "workspaces", null, ct))!.Select(w => new ClockifyWorkspaceDto(w.Id, w.Name ?? "")).ToList();

    public async Task<IReadOnlyList<ClockifyClientDto>> GetClientsAsync(string ws, CancellationToken ct) =>
        (await PagedAsync<ClientDto>($"workspaces/{ws}/clients", "", ct)).Select(c => new ClockifyClientDto(c.Id, c.Name ?? "", c.Archived)).ToList();

    public async Task<IReadOnlyList<ClockifyProjectDto>> GetProjectsAsync(string ws, CancellationToken ct) =>
        (await PagedAsync<ProjectDto>($"workspaces/{ws}/projects", "archived=false", ct))
            .Select(p => new ClockifyProjectDto(p.Id, p.Name ?? "", p.ClientId, p.ClientName, p.Billable, p.Archived)).ToList();

    public async Task<IReadOnlyList<ClockifyTaskDto>> GetTasksAsync(string ws, string projectId, CancellationToken ct) =>
        (await PagedAsync<TaskDto>($"workspaces/{ws}/projects/{projectId}/tasks", "", ct))
            .Select(t => new ClockifyTaskDto(t.Id, t.Name ?? "", t.Status ?? "ACTIVE")).ToList();

    public async Task<IReadOnlyList<ClockifyTimeEntryDto>> GetTimeEntriesAsync(string ws, string userId, DateTime startUtc, DateTime endUtc, CancellationToken ct)
    {
        var q = $"start={Iso(startUtc)}&end={Iso(endUtc)}";
        return (await PagedAsync<TimeEntryDto>($"workspaces/{ws}/user/{userId}/time-entries", q, ct)).Select(Map).ToList();
    }

    public async Task<ClockifyTimeEntryDto?> GetTimeEntryAsync(string ws, string entryId, CancellationToken ct)
    {
        try
        {
            var e = await SendAsync<TimeEntryDto>(HttpMethod.Get, $"workspaces/{ws}/time-entries/{entryId}", null, ct);
            return e is null ? null : Map(e);
        }
        catch (ClockifyApiException ex) when (ex.StatusCode is 404)
        {
            return null;
        }
    }

    public async Task<ClockifyTimeEntryDto> CreateTimeEntryAsync(string ws, ClockifyTimeEntryRequest r, CancellationToken ct) =>
        Map((await SendAsync<TimeEntryDto>(HttpMethod.Post, $"workspaces/{ws}/time-entries", ToBody(r), ct))!);

    public async Task<ClockifyTimeEntryDto> UpdateTimeEntryAsync(string ws, string entryId, ClockifyTimeEntryRequest r, CancellationToken ct) =>
        Map((await SendAsync<TimeEntryDto>(HttpMethod.Put, $"workspaces/{ws}/time-entries/{entryId}", ToBody(r), ct))!);

    public async Task DeleteTimeEntryAsync(string ws, string entryId, CancellationToken ct) =>
        await SendAsync<JsonElement?>(HttpMethod.Delete, $"workspaces/{ws}/time-entries/{entryId}", null, ct);

    private static object ToBody(ClockifyTimeEntryRequest r) => new
    {
        start = Iso(r.Start), end = Iso(r.End), description = r.Description, projectId = r.ProjectId, taskId = r.TaskId, billable = r.Billable,
    };

    private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static ClockifyTimeEntryDto Map(TimeEntryDto e) => new(
        e.Id, e.Description, e.ProjectId, e.TaskId, e.Billable,
        e.TimeInterval?.Start?.ToUniversalTime() ?? DateTime.MinValue, e.TimeInterval?.End?.ToUniversalTime());

    private async Task<List<T>> PagedAsync<T>(string path, string query, CancellationToken ct)
    {
        var all = new List<T>();
        var size = options.Value.PageSize;
        for (var page = 1; page <= 100; page++)
        {
            var sep = string.IsNullOrEmpty(query) ? "" : "&";
            var batch = await SendAsync<List<T>>(HttpMethod.Get, $"{path}?{query}{sep}page={page}&page-size={size}", null, ct) ?? [];
            all.AddRange(batch);
            if (batch.Count < size) break;
        }
        return all;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (!IsConfigured) throw new ClockifyApiException(401, "CLOCKIFY_API_KEY не задан");
        using var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-Api-Key", options.Value.ApiKey);
        if (body is not null) req.Content = JsonContent.Create(body, options: Json);

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ClockifyApiException(0, "Сеть: " + ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ClockifyApiException(0, "Таймаут запроса к Clockify");
        }

        using (resp)
        {
            if (resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode == HttpStatusCode.NoContent || resp.Content.Headers.ContentLength == 0) return default;
                var text = await resp.Content.ReadAsStringAsync(ct);
                return string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<T>(text, Json);
            }

            var error = await resp.Content.ReadAsStringAsync(ct);
            TimeSpan? retryAfter = resp.Headers.RetryAfter?.Delta
                ?? (resp.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : null);
            if ((int)resp.StatusCode == 429) retryAfter ??= TimeSpan.FromSeconds(10);
            // Never log the API key; body is truncated.
            log.LogWarning("Clockify {Method} {Path} → {Status}: {Body}", method, path.Split('?')[0], (int)resp.StatusCode, Truncate(error, 300));
            throw new ClockifyApiException((int)resp.StatusCode, Truncate(error, 300), retryAfter);
        }
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    private sealed record UserDto(string Id, string? Name, string? Email, string? ActiveWorkspace, string? DefaultWorkspace);
    private sealed record WorkspaceDto(string Id, string? Name);
    private sealed record ClientDto(string Id, string? Name, bool Archived);
    private sealed record ProjectDto(string Id, string? Name, string? ClientId, string? ClientName, bool Billable, bool Archived);
    private sealed record TaskDto(string Id, string? Name, string? Status);
    private sealed record TimeIntervalDto(DateTime? Start, DateTime? End);
    private sealed record TimeEntryDto(string Id, string? Description, string? ProjectId, string? TaskId, bool Billable, TimeIntervalDto? TimeInterval);
}
