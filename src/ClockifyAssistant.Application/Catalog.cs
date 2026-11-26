using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClockifyAssistant.Application;

public sealed record ResolveResult(CatalogProject? Project, string? ClientName, IReadOnlyList<CatalogProject> Candidates, string? Problem);

/// <summary>Maps free-form client/project names to real catalog projects. Never guesses between several candidates.</summary>
public static class ProjectMatcher
{
    public static string? ResolveClient(string? raw, IReadOnlyList<ProjectAlias> aliases, IReadOnlyList<string> clientNames)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var key = TextNormalizer.Key(raw);
        if (key.Length == 0) return null;

        var exact = clientNames.FirstOrDefault(c => TextNormalizer.Key(c) == key);
        if (exact is not null) return exact;

        var alias = aliases.FirstOrDefault(a => TextNormalizer.Key(a.Alias) == key)
                    ?? aliases.Where(a => MatchesInflected(key, TextNormalizer.Key(a.Alias)))
                              .OrderByDescending(a => a.Alias.Length).FirstOrDefault();
        if (alias is not null) return alias.ClientName;

        var partial = clientNames.Where(c => TextNormalizer.Key(c).StartsWith(key) || (key.Length >= 4 && TextNormalizer.Key(c).Contains(key))).ToList();
        return partial.Count == 1 ? partial[0] : null;
    }

    /// <summary>Russian inflection: "полярису" ~ "полярис", "юникам" ~ "юники" (stem without the last vowel).</summary>
    private static bool MatchesInflected(string key, string alias)
    {
        if (alias.Length < 3) return false;
        if (key.StartsWith(alias)) return key.Length - alias.Length <= 3;
        var stem = alias.Length >= 5 && "аеёиоуыэюяьй".Contains(alias[^1]) ? alias[..^1] : null;
        return stem is not null && key.StartsWith(stem) && key.Length - stem.Length <= 3;
    }

    public static ResolveResult Resolve(
        string? rawClient, string? rawProject, IReadOnlyList<CatalogProject> projects, IReadOnlyList<ProjectAlias> aliases, string defaultClientProject)
    {
        var active = projects.Where(p => !p.Archived).ToList();
        var clientNames = active.Select(p => p.ClientName).Where(n => !string.IsNullOrEmpty(n)).Distinct().Cast<string>().ToList();
        var client = ResolveClient(rawClient, aliases, clientNames);

        if (rawClient is not null && client is null)
        {
            var candidates = active.Where(p => p.ClientName is not null &&
                TextNormalizer.Key(p.ClientName).Contains(TextNormalizer.Key(rawClient)[..Math.Min(3, TextNormalizer.Key(rawClient).Length)])).Take(6).ToList();
            return new(null, null, candidates, $"клиент «{rawClient}» не найден");
        }

        var pool = client is null ? active : active.Where(p => p.ClientName == client).ToList();
        if (!string.IsNullOrWhiteSpace(rawProject))
        {
            var pk = TextNormalizer.Key(rawProject);
            var matched = pool.Where(p => TextNormalizer.Key(p.Name) == pk).ToList();
            if (matched.Count == 0) matched = pool.Where(p => TextNormalizer.Key(p.Name).Contains(pk)).ToList();
            if (matched.Count == 1) return new(matched[0], matched[0].ClientName, [], null);
            return new(null, client, matched.Count > 0 ? matched : pool.Take(8).ToList(),
                matched.Count > 1 ? $"несколько проектов «{rawProject}»" : $"проект «{rawProject}» не найден");
        }

        if (client is null) return new(null, null, [], "не указан клиент");
        if (pool.Count == 1) return new(pool[0], client, [], null);

        var def = pool.Where(p => TextNormalizer.Key(p.Name) == TextNormalizer.Key(defaultClientProject)).ToList();
        if (def.Count == 1) return new(def[0], client, [], null);
        return new(null, client, pool, pool.Count == 0 ? $"у клиента {client} нет активных проектов" : "уточните проект");
    }
}

public sealed class ProjectResolver(IAppDbContext db, IOptions<AppOptions> options)
{
    public async Task<ResolveResult> ResolveAsync(string? client, string? project, CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var aliases = await db.Aliases.AsNoTracking().ToListAsync(ct);
        return ProjectMatcher.Resolve(client, project, projects, aliases, options.Value.DefaultClientProject);
    }

    public async Task<CatalogProject?> FindExactAsync(string clientName, string projectName, CancellationToken ct)
    {
        var all = await db.Projects.Where(p => !p.Archived).ToListAsync(ct);
        return all.FirstOrDefault(p => TextNormalizer.Key(p.Name) == TextNormalizer.Key(projectName) &&
                                       TextNormalizer.Key(p.ClientName ?? "") == TextNormalizer.Key(clientName));
    }
}

public sealed class ClockifyCatalogService(IAppDbContext db, IClockifyApi api, IOptions<AppOptions> options, ILogger<ClockifyCatalogService> log)
{
    public async Task<UserSettings> GetSettingsAsync(CancellationToken ct)
    {
        var s = await db.UserSettings.OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (s is null)
        {
            var o = options.Value;
            s = new UserSettings
            {
                TelegramUserId = o.AllowedTelegramUserId, TimeZone = o.TimeZone, TargetMinutes = o.TargetMinutes,
                WorkStart = o.WorkStart, WorkEnd = o.WorkEnd,
            };
            db.UserSettings.Add(s);
            await db.SaveChangesAsync(ct);
        }
        return s;
    }

    /// <summary>Ensures workspace and user ids are known (read-only calls).</summary>
    public async Task<(string WorkspaceId, string UserId)> EnsureIdentityAsync(CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        if (!string.IsNullOrWhiteSpace(s.ClockifyWorkspaceId) && !string.IsNullOrWhiteSpace(s.ClockifyUserId))
            return (s.ClockifyWorkspaceId, s.ClockifyUserId);

        var user = await api.GetCurrentUserAsync(ct);
        s.ClockifyUserId = user.Id;
        s.ClockifyWorkspaceId = new[] { options.Value.ClockifyWorkspaceId, user.ActiveWorkspace, user.DefaultWorkspace }
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
            ?? throw new InvalidOperationException("Не удалось определить workspace Clockify");
        await db.SaveChangesAsync(ct);
        return (s.ClockifyWorkspaceId, s.ClockifyUserId);
    }

    public async Task<string> RefreshAsync(CancellationToken ct)
    {
        var (ws, _) = await EnsureIdentityAsync(ct);
        var clients = await api.GetClientsAsync(ws, ct);
        var projects = await api.GetProjectsAsync(ws, ct);

        var existingClients = await db.Clients.Where(c => c.WorkspaceId == ws).ToDictionaryAsync(c => c.ExternalId, ct);
        foreach (var c in clients)
        {
            if (!existingClients.TryGetValue(c.Id, out var e)) db.Clients.Add(e = new CatalogClient { ExternalId = c.Id, WorkspaceId = ws });
            e.Name = c.Name;
            e.Archived = c.Archived;
        }

        var clientNames = clients.ToDictionary(c => c.Id, c => c.Name);
        var existing = await db.Projects.Include(p => p.Tasks).Where(p => p.WorkspaceId == ws).ToDictionaryAsync(p => p.ExternalId, ct);
        var seen = new HashSet<string>();
        var tasksForbidden = false;
        foreach (var p in projects)
        {
            seen.Add(p.Id);
            if (!existing.TryGetValue(p.Id, out var e)) db.Projects.Add(e = new CatalogProject { ExternalId = p.Id, WorkspaceId = ws });
            e.Name = p.Name;
            e.ClientExternalId = p.ClientId;
            e.ClientName = p.ClientName ?? (p.ClientId is not null && clientNames.TryGetValue(p.ClientId, out var cn) ? cn : null);
            e.Billable = p.Billable;
            e.Archived = p.Archived;

            if (tasksForbidden) continue;
            try
            {
                var tasks = await api.GetTasksAsync(ws, p.Id, ct);
                foreach (var t in tasks)
                {
                    var et = e.Tasks.FirstOrDefault(x => x.ExternalId == t.Id);
                    if (et is null) e.Tasks.Add(et = new CatalogTask { ExternalId = t.Id });
                    et.Name = t.Name;
                    et.Active = !string.Equals(t.Status, "DONE", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (ClockifyApiException ex) when (ex.StatusCode == 403)
            {
                // Project tasks are optional (entries are created without taskId); non-admins often can't list them.
                tasksForbidden = true;
                log.LogInformation("Нет прав на чтение задач проектов Clockify — задачи пропущены");
            }
            catch (ClockifyApiException ex) when (!ex.IsAuth)
            {
                log.LogWarning("Не удалось получить задачи проекта {Project}: {Status}", p.Name, ex.StatusCode);
            }
        }
        // Projects missing from the active list are treated as archived (they may still be referenced by history).
        foreach (var (id, p) in existing) if (!seen.Contains(id)) p.Archived = true;

        await db.SaveChangesAsync(ct);
        var relinked = await RelinkTemplateEntriesAsync(ct);
        log.LogInformation("Каталог Clockify обновлён: {Clients} клиентов, {Projects} проектов, привязано записей: {Relinked}",
            clients.Count, projects.Count, relinked);
        return $"Каталог обновлён: клиентов {clients.Count}, проектов {projects.Count(p => !p.Archived)}.";
    }

    /// <summary>Template entries created before the catalog was available get their project now.</summary>
    private async Task<int> RelinkTemplateEntriesAsync(CancellationToken ct)
    {
        var pending = await db.WorkEntries.Include(e => e.Template)
            .Where(e => e.Status == EntryStatus.NeedsClarification && e.ProjectId == null && e.TemplateId != null)
            .ToListAsync(ct);
        if (pending.Count == 0) return 0;
        var projects = await db.Projects.Where(p => !p.Archived).ToListAsync(ct);
        var count = 0;
        foreach (var e in pending)
        {
            var t = e.Template!;
            var client = t.ClientName == "*" ? e.RawClient : t.ClientName;
            var p = projects.FirstOrDefault(x => TextNormalizer.Key(x.Name) == TextNormalizer.Key(t.ProjectName) &&
                                                 TextNormalizer.Key(x.ClientName ?? "") == TextNormalizer.Key(client ?? ""));
            if (p is null) continue;
            e.ProjectId = p.Id;
            e.ClarificationNote = null;
            e.Status = e.Source is EntrySource.DailyTemplate or EntrySource.WeeklyTemplate ? EntryStatus.AssumedRecurring : EntryStatus.Confirmed;
            count++;
        }
        await db.SaveChangesAsync(ct);
        return count;
    }

    /// <summary>Reports templates whose client/project cannot be found in the catalog.</summary>
    public async Task<IReadOnlyList<string>> ValidateTemplatesAsync(CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking().Where(p => !p.Archived).ToListAsync(ct);
        var templates = await db.Templates.AsNoTracking().Where(t => t.Active && t.ClientName != "*").ToListAsync(ct);
        return templates
            .Where(t => !projects.Any(p => TextNormalizer.Key(p.Name) == TextNormalizer.Key(t.ProjectName) &&
                                           TextNormalizer.Key(p.ClientName ?? "") == TextNormalizer.Key(t.ClientName)))
            .Select(t => $"#{t.Id} {t.ClientName} / {t.ProjectName} — {t.Description}")
            .Distinct().ToList();
    }
}
