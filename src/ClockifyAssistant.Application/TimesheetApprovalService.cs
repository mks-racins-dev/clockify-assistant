using System.Text.Json;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClockifyAssistant.Application;

public sealed record ApprovalResult(bool Approved, string Message, int? RevisionId = null);

public sealed class TimesheetApprovalService(IAppDbContext db, TimeContext time, IOptions<AppOptions> options, ILogger<TimesheetApprovalService> log)
{
    /// <summary>
    /// UC-16: explicit approval of one concrete version. The snapshot is frozen and outbox operations are created
    /// in the same transaction. Re-approving is a no-op (UC-24).
    /// </summary>
    public async Task<ApprovalResult> ApproveAsync(int revisionId, string hashPrefix, long telegramUserId, CancellationToken ct)
    {
        if (telegramUserId != options.Value.AllowedTelegramUserId) return new(false, "Нет доступа.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var revision = await db.Revisions.Include(r => r.Entries).Include(r => r.WorkDay).ThenInclude(d => d!.Entries)
            .FirstOrDefaultAsync(r => r.Id == revisionId, ct);
        if (revision is null) return new(false, "Версия не найдена.");
        var day = revision.WorkDay!;

        if (revision.Status == RevisionStatus.Approved) return new(false, $"Версия {revision.Version} уже утверждена.", revision.Id);
        if (revision.Status != RevisionStatus.AwaitingApproval || day.CurrentVersion != revision.Version)
            return new(false, $"Эта сводка устарела (версия {revision.Version}, текущая {day.CurrentVersion}). Нажмите «Обновить сводку».");
        if (!revision.PayloadHash.StartsWith(hashPrefix, StringComparison.OrdinalIgnoreCase))
            return new(false, "Подпись версии не совпадает. Обновите сводку.");
        if (day.Status != WorkDayStatus.AwaitingApproval)
            return new(false, "После формирования сводки были изменения. Нажмите «Обновить сводку».");

        // Validate: every operation has a project, interval is sane, the draft has not changed since the snapshot.
        var errors = new List<string>();
        var entries = day.Entries.ToDictionary(e => e.Id);
        foreach (var s in revision.Entries.Where(s => s.Operation is not null))
        {
            if (s.Operation != SyncOperationType.Delete && string.IsNullOrEmpty(s.ProjectExternalId)) errors.Add($"№{s.Number}: нет проекта");
            if (s.Operation != SyncOperationType.Delete && s.EndUtc <= s.StartUtc) errors.Add($"№{s.Number}: пустой интервал");
            if (!entries.TryGetValue(s.WorkEntryId, out var e)) { errors.Add($"№{s.Number}: запись удалена"); continue; }
            if (s.Operation != SyncOperationType.Delete && (e.Description != s.Description || e.Status is EntryStatus.Cancelled or EntryStatus.NeedsClarification))
                errors.Add($"№{s.Number}: запись изменена после формирования сводки");
        }
        var projectIds = revision.Entries.Where(s => s.ProjectExternalId != null).Select(s => s.ProjectExternalId!).Distinct().ToList();
        var archived = await db.Projects.Where(p => projectIds.Contains(p.ExternalId) && p.Archived).Select(p => p.Name).ToListAsync(ct);
        if (archived.Count > 0 && revision.Entries.Any(s => s.Operation is SyncOperationType.Create or SyncOperationType.Update && archived.Count > 0))
            errors.Add("архивные проекты: " + string.Join(", ", archived));
        if (errors.Count > 0) return new(false, "Утверждение отклонено:\n" + string.Join("\n", errors));

        var now = time.NowUtc;
        revision.Status = RevisionStatus.Approved;
        revision.ApprovedUtc = now;
        revision.ApprovedBy = telegramUserId;
        day.TransitionTo(WorkDayStatus.Approved);

        foreach (var s in revision.Entries.Where(s => s.Operation is not null))
        {
            var entry = entries[s.WorkEntryId];
            db.Outbox.Add(new OutboxMessage
            {
                OperationId = Guid.NewGuid(),
                RevisionId = revision.Id,
                RevisionEntryId = s.Id,
                WorkEntryId = s.WorkEntryId,
                Type = s.Operation!.Value,
                ExternalId = s.ExistingExternalId,
                ExpectedRemoteFingerprint = s.Operation == SyncOperationType.Create ? null : await PreviousFingerprintAsync(s.WorkEntryId, ct),
                Payload = JsonSerializer.Serialize(new ClockifyTimeEntryRequest(s.StartUtc, s.EndUtc, s.Description, s.ProjectExternalId, s.TaskExternalId, s.Billable)),
                Status = OutboxStatus.Pending,
                NextAttemptUtc = now,
                CreatedUtc = now,
            });
            if (s.Operation != SyncOperationType.Delete) entry.Status = EntryStatus.Confirmed;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Concurrent approval: unique outbox (RevisionEntryId) and WorkDay xmin let only one request win.
            return new(false, "Версия уже утверждена параллельным запросом.", revision.Id);
        }
        log.LogInformation("Версия {Version} за {Date} утверждена", revision.Version, day.Date);
        return new(true, $"Версия {revision.Version} утверждена. Записываю в Clockify…", revision.Id);
    }

    /// <summary>Fingerprint of what we last wrote to Clockify for this entry (used to detect manual edits, UC-22).</summary>
    private async Task<string?> PreviousFingerprintAsync(int workEntryId, CancellationToken ct)
    {
        var prev = await db.RevisionEntries.AsNoTracking()
            .Where(re => re.WorkEntryId == workEntryId && re.Operation != SyncOperationType.Delete &&
                         db.Outbox.Any(o => o.RevisionEntryId == re.Id && o.Status == OutboxStatus.Succeeded))
            .OrderByDescending(re => re.Id).FirstOrDefaultAsync(ct);
        return prev is null ? null : PayloadHasher.RemoteFingerprint(prev.ProjectExternalId, prev.Description, prev.StartUtc, prev.EndUtc);
    }

    /// <summary>UC-23: cancel approval atomically while nothing has been sent yet.</summary>
    public async Task<string> CancelAsync(int revisionId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var revision = await db.Revisions.Include(r => r.WorkDay).FirstOrDefaultAsync(r => r.Id == revisionId, ct);
        if (revision is null || revision.Status != RevisionStatus.Approved) return "Эту версию нельзя отменить.";
        var ops = await db.Outbox.Where(o => o.RevisionId == revisionId).ToListAsync(ct);
        if (ops.Any(o => o.Started))
            return "Отправка уже началась — отменить нельзя. Внесите исправления, будет создана новая ревизия.";

        foreach (var o in ops) o.Status = OutboxStatus.Cancelled;
        revision.Status = RevisionStatus.Cancelled;
        revision.WorkDay!.Status = WorkDayStatus.Draft;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return $"Утверждение версии {revision.Version} отменено. Черновик сохранён.";
    }
}
