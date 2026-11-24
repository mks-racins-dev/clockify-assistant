using System.Text.Json;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClockifyAssistant.Application;

public sealed record SyncReport(int Succeeded, int Failed, int ManualReview, int Pending, IReadOnlyList<string> Problems, bool AuthError);

/// <summary>
/// Processes outbox operations sequentially. Never blindly repeats a POST: before every create it reconciles
/// with Clockify (lost responses, duplicates). PUT/DELETE check that the remote entry was not changed manually.
/// </summary>
public sealed class ClockifySyncService(
    IAppDbContext db, IClockifyApi api, ClockifyCatalogService catalog, TimeContext time, IOptions<AppOptions> options,
    INotifier notifier, ILogger<ClockifySyncService> log)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<SyncReport> ProcessPendingAsync(CancellationToken ct)
    {
        if (!api.IsConfigured) return new(0, 0, 0, 0, ["Clockify не настроен"], false);
        await Gate.WaitAsync(ct);
        try
        {
            return await ProcessCoreAsync(ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<SyncReport> ProcessCoreAsync(CancellationToken ct)
    {
        var now = time.NowUtc;
        var ops = await db.Outbox
            .Where(o => (o.Status == OutboxStatus.Pending && (o.NextAttemptUtc == null || o.NextAttemptUtc <= now)) ||
                        (o.Status == OutboxStatus.InProgress && o.LeaseUntilUtc < now))
            .OrderBy(o => o.Id).ToListAsync(ct);
        if (ops.Count == 0) return new(0, 0, 0, 0, [], false);

        var (ws, userId) = await catalog.EnsureIdentityAsync(ct);
        var problems = new List<string>();
        var authError = false;
        var touchedRevisions = ops.Select(o => o.RevisionId).Distinct().ToList();

        foreach (var revId in touchedRevisions)
        {
            var day = await db.Revisions.Where(r => r.Id == revId).Select(r => r.WorkDay).FirstAsync(ct);
            if (day!.Status == WorkDayStatus.Approved || day.Status is WorkDayStatus.PartiallySynced or WorkDayStatus.SyncFailed)
                day.TransitionTo(WorkDayStatus.Syncing);
        }
        await db.SaveChangesAsync(ct);

        foreach (var op in ops)
        {
            ct.ThrowIfCancellationRequested();
            if (authError) break;

            op.Status = OutboxStatus.InProgress;
            op.Started = true;
            op.Attempts++;
            op.LeaseUntilUtc = time.NowUtc.AddMinutes(2);
            await db.SaveChangesAsync(ct);

            var entry = await db.WorkEntries.FirstAsync(e => e.Id == op.WorkEntryId, ct);
            var request = JsonSerializer.Deserialize<ClockifyTimeEntryRequest>(op.Payload)!;
            string status;
            string? error = null;
            try
            {
                status = op.Type switch
                {
                    SyncOperationType.Create => await CreateAsync(ws, userId, op, entry, request, ct),
                    SyncOperationType.Update => await UpdateAsync(ws, op, entry, request, ct),
                    _ => await DeleteAsync(ws, op, entry, ct),
                };
            }
            catch (ClockifyApiException ex)
            {
                error = $"{ex.StatusCode}: {ex.Message}";
                if (ex.IsAuth)
                {
                    authError = true;
                    op.Status = OutboxStatus.Pending; // resume after the key is fixed
                    op.NextAttemptUtc = time.NowUtc.AddMinutes(30);
                    status = "AuthError";
                    problems.Add("Clockify отклонил ключ API (401/403). Синхронизация остановлена — проверьте CLOCKIFY_API_KEY.");
                }
                else if (ex.IsTransient && op.Attempts < options.Value.MaxSyncAttempts)
                {
                    op.Status = OutboxStatus.Pending;
                    op.NextAttemptUtc = time.NowUtc + (ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(900, 30 * Math.Pow(2, op.Attempts))));
                    status = "RetryScheduled";
                }
                else if (ex.StatusCode == 0)
                {
                    // Outcome unknown after all attempts — a human must check Clockify; never retry blindly.
                    op.Status = OutboxStatus.NeedsManualReview;
                    status = "Unknown";
                    problems.Add($"«{entry.Description}»: нет ответа от Clockify, проверьте вручную (/pending).");
                }
                else
                {
                    op.Status = OutboxStatus.Failed;
                    entry.Status = EntryStatus.Failed;
                    status = "Failed";
                    problems.Add($"«{entry.Description}»: Clockify вернул ошибку {ex.StatusCode}. Исправьте запись и утвердите новую версию.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // Response unknown: the next attempt starts with reconciliation, never a blind POST.
                error = ex.Message;
                op.Status = op.Attempts < options.Value.MaxSyncAttempts ? OutboxStatus.Pending : OutboxStatus.NeedsManualReview;
                op.NextAttemptUtc = time.NowUtc.AddSeconds(Math.Min(900, 30 * Math.Pow(2, op.Attempts)));
                status = "Unknown";
                if (op.Status == OutboxStatus.NeedsManualReview) problems.Add($"«{entry.Description}»: нет ответа от Clockify, проверьте вручную.");
            }

            op.LastError = error ?? op.LastError;
            op.LeaseUntilUtc = null;
            db.SyncLogs.Add(new ClockifySyncLog
            {
                OperationId = op.OperationId, RevisionEntryId = op.RevisionEntryId, Attempt = op.Attempts, Status = status,
                ExternalId = op.ExternalId, Error = error, CreatedUtc = time.NowUtc,
            });
            if (op.Status == OutboxStatus.NeedsManualReview && error is null) problems.Add(op.LastError ?? "требуется ручная проверка");
            await db.SaveChangesAsync(ct);
        }

        var report = await FinishRevisionsAsync(ws, userId, touchedRevisions, problems, authError, ct);
        return report;
    }

    private async Task<string> CreateAsync(string ws, string userId, OutboxMessage op, WorkEntry entry, ClockifyTimeEntryRequest req, CancellationToken ct)
    {
        // Reconcile first: a previous attempt may have succeeded with a lost response, or the entry may already exist.
        var remote = await api.GetTimeEntriesAsync(ws, userId, req.Start.AddMinutes(-1), req.End.AddMinutes(1), ct);
        var matches = remote.Where(r => r.ProjectId == req.ProjectId &&
                                        string.Equals(r.Description?.Trim(), req.Description.Trim(), StringComparison.OrdinalIgnoreCase) &&
                                        Math.Abs((r.Start - req.Start).TotalSeconds) < 60).ToList();
        if (matches.Count > 1)
        {
            op.Status = OutboxStatus.NeedsManualReview;
            op.LastError = $"«{req.Description}»: в Clockify найдено несколько похожих записей — проверьте вручную.";
            return "Ambiguous";
        }
        var created = matches.Count == 1 ? matches[0] : await api.CreateTimeEntryAsync(ws, req, ct);
        MarkSynced(op, entry, created.Id, req);
        return matches.Count == 1 ? "Reconciled" : "Created";
    }

    private async Task<string> UpdateAsync(string ws, OutboxMessage op, WorkEntry entry, ClockifyTimeEntryRequest req, CancellationToken ct)
    {
        var current = await api.GetTimeEntryAsync(ws, op.ExternalId!, ct);
        if (current is null)
        {
            op.Status = OutboxStatus.NeedsManualReview;
            op.LastError = $"«{req.Description}»: запись удалена в Clockify вручную. Решите: создать заново или исключить.";
            return "Conflict";
        }
        var fp = PayloadHasher.RemoteFingerprint(current.ProjectId, current.Description, current.Start, current.End);
        var targetFp = PayloadHasher.RemoteFingerprint(req.ProjectId, req.Description, req.Start, req.End);
        if (fp == targetFp) { MarkSynced(op, entry, current.Id, req); return "AlreadyApplied"; }
        if (op.ExpectedRemoteFingerprint is not null && fp != op.ExpectedRemoteFingerprint)
        {
            op.Status = OutboxStatus.NeedsManualReview;
            op.LastError = $"«{req.Description}»: запись изменена в Clockify вручную. Изменение не отправлено (UC-22).";
            return "Conflict";
        }
        var updated = await api.UpdateTimeEntryAsync(ws, op.ExternalId!, req, ct);
        MarkSynced(op, entry, updated.Id, req);
        return "Updated";
    }

    private async Task<string> DeleteAsync(string ws, OutboxMessage op, WorkEntry entry, CancellationToken ct)
    {
        var current = await api.GetTimeEntryAsync(ws, op.ExternalId!, ct);
        if (current is not null)
        {
            var fp = PayloadHasher.RemoteFingerprint(current.ProjectId, current.Description, current.Start, current.End);
            if (op.ExpectedRemoteFingerprint is not null && fp != op.ExpectedRemoteFingerprint)
            {
                op.Status = OutboxStatus.NeedsManualReview;
                op.LastError = $"«{entry.Description}»: запись изменена в Clockify вручную — удаление не выполнено.";
                return "Conflict";
            }
            await api.DeleteTimeEntryAsync(ws, op.ExternalId!, ct);
        }
        op.Status = OutboxStatus.Succeeded;
        entry.ExternalId = null;
        return current is null ? "AlreadyDeleted" : "Deleted";
    }

    private static void MarkSynced(OutboxMessage op, WorkEntry entry, string externalId, ClockifyTimeEntryRequest req)
    {
        op.Status = OutboxStatus.Succeeded;
        op.ExternalId = externalId;
        entry.ExternalId = externalId;
        entry.StartUtc = req.Start;
        entry.EndUtc = req.End;
        entry.Status = EntryStatus.Synced;
    }

    private async Task<SyncReport> FinishRevisionsAsync(
        string ws, string userId, List<int> revisionIds, List<string> problems, bool authError, CancellationToken ct)
    {
        int ok = 0, failed = 0, manual = 0, pending = 0;
        foreach (var revId in revisionIds)
        {
            var revision = await db.Revisions.Include(r => r.WorkDay).FirstAsync(r => r.Id == revId, ct);
            var ops = await db.Outbox.Where(o => o.RevisionId == revId && o.Status != OutboxStatus.Cancelled).ToListAsync(ct);
            var s = ops.Count(o => o.Status == OutboxStatus.Succeeded);
            var f = ops.Count(o => o.Status == OutboxStatus.Failed);
            var m = ops.Count(o => o.Status == OutboxStatus.NeedsManualReview);
            var p = ops.Count(o => o.Status is OutboxStatus.Pending or OutboxStatus.InProgress);
            ok += s; failed += f; manual += m; pending += p;
            if (p > 0) continue;

            var day = revision.WorkDay!;
            var next = s == ops.Count ? WorkDayStatus.Synced : s > 0 ? WorkDayStatus.PartiallySynced : WorkDayStatus.SyncFailed;
            if (day.Status == WorkDayStatus.Syncing) day.TransitionTo(next);

            // Verify: every created/updated entry is visible in Clockify.
            string verify = "";
            if (next == WorkDayStatus.Synced)
            {
                try
                {
                    var (from, to) = time.DayRangeUtc(day.Date);
                    var remoteIds = (await api.GetTimeEntriesAsync(ws, userId, from, to, ct)).Select(r => r.Id).ToHashSet();
                    var missing = ops.Count(o => o.Type != SyncOperationType.Delete && o.ExternalId is not null && !remoteIds.Contains(o.ExternalId));
                    verify = missing == 0 ? " Сверка с Clockify: всё на месте." : $" ⚠️ Сверка: не найдено записей в Clockify: {missing}.";
                }
                catch (ClockifyApiException) { verify = " Сверку выполнить не удалось."; }
            }
            await db.SaveChangesAsync(ct);

            var key = $"sync:{revId}:{next}";
            if (!await db.Notifications.AnyAsync(n => n.Key == key, ct))
            {
                var text = next switch
                {
                    WorkDayStatus.Synced => $"✅ {day.Date:dd.MM} версия {revision.Version}: записано в Clockify ({s}).{verify}",
                    WorkDayStatus.PartiallySynced => $"⚠️ {day.Date:dd.MM} версия {revision.Version}: записано частично — {s} из {ops.Count}.",
                    _ => $"❌ {day.Date:dd.MM} версия {revision.Version}: запись в Clockify не выполнена.",
                };
                var dayProblems = problems.Distinct().ToList();
                if (dayProblems.Count > 0) text += "\n" + string.Join("\n", dayProblems.Select(x => "• " + x));
                await notifier.SendAsync(text, ct);
                db.Notifications.Add(new NotificationLog { Key = key, SentUtc = time.NowUtc });
                await db.SaveChangesAsync(ct);
            }
        }
        if (authError && !await db.Notifications.AnyAsync(n => n.Key == $"auth:{time.Today}", ct))
        {
            await notifier.SendAsync("⛔ Clockify отклонил ключ API. Синхронизация приостановлена.", ct);
            db.Notifications.Add(new NotificationLog { Key = $"auth:{time.Today}", SentUtc = time.NowUtc });
            await db.SaveChangesAsync(ct);
        }
        log.LogInformation("Sync: ok={Ok} failed={Failed} manual={Manual} pending={Pending}", ok, failed, manual, pending);
        return new(ok, failed, manual, pending, problems, authError);
    }

    /// <summary>UC-22 resolution: re-queue a conflicting operation without the remote check, or drop it.</summary>
    public async Task<string> ResolveConflictAsync(long outboxId, bool force, CancellationToken ct)
    {
        var op = await db.Outbox.FirstOrDefaultAsync(o => o.Id == outboxId && o.Status == OutboxStatus.NeedsManualReview, ct);
        if (op is null) return "Операция не найдена или уже обработана.";
        if (force)
        {
            op.ExpectedRemoteFingerprint = null;
            if (op.Type == SyncOperationType.Update && op.LastError?.Contains("удалена") == true) op.Type = SyncOperationType.Create;
            op.Status = OutboxStatus.Pending;
            op.NextAttemptUtc = time.NowUtc;
        }
        else
        {
            op.Status = OutboxStatus.Cancelled;
        }
        var day = await db.Revisions.Where(r => r.Id == op.RevisionId).Select(r => r.WorkDay).FirstAsync(ct);
        if (force && day!.Status is WorkDayStatus.PartiallySynced or WorkDayStatus.SyncFailed) day.TransitionTo(WorkDayStatus.Syncing);
        await db.SaveChangesAsync(ct);
        return force ? "Операция поставлена в очередь повторно." : "Операция отменена, версия в Clockify сохранена.";
    }
}
