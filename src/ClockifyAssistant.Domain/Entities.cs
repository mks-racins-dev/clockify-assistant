namespace ClockifyAssistant.Domain;

public sealed class UserSettings
{
    public int Id { get; set; }
    public long TelegramUserId { get; set; }
    public long? TelegramChatId { get; set; }
    public string TimeZone { get; set; } = "Europe/Riga";
    public int TargetMinutes { get; set; } = 480;
    public TimeOnly WorkStart { get; set; } = new(8, 0);
    public TimeOnly WorkEnd { get; set; } = new(16, 0);
    public TimeOnly SummaryTime { get; set; } = new(16, 0);
    public TimeOnly ReminderTime { get; set; } = new(18, 0);
    public string? ClockifyWorkspaceId { get; set; }
    public string? ClockifyUserId { get; set; }
    /// <summary>Day chosen with "📅 Другой день"; valid only on <see cref="ActiveDateSetOn"/> (resets at midnight).</summary>
    public DateOnly? ActiveDate { get; set; }
    public DateOnly? ActiveDateSetOn { get; set; }

    public DateOnly WorkingDate(DateOnly today) => ActiveDate is { } d && ActiveDateSetOn == today ? d : today;
}

public sealed class CatalogClient
{
    public int Id { get; set; }
    public string ExternalId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Archived { get; set; }
}

public sealed class CatalogProject
{
    public int Id { get; set; }
    public string ExternalId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ClientExternalId { get; set; }
    public string? ClientName { get; set; }
    public bool Billable { get; set; }
    public bool Archived { get; set; }
    public List<CatalogTask> Tasks { get; set; } = [];

    public string DisplayName => string.IsNullOrEmpty(ClientName) ? Name : $"{ClientName} / {Name}";
}

public sealed class CatalogTask
{
    public int Id { get; set; }
    public string ExternalId { get; set; } = "";
    public int ProjectId { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
}

/// <summary>Alias for a client name (e.g. "полярис" → "Polaris").</summary>
public sealed class ProjectAlias
{
    public int Id { get; set; }
    public string Alias { get; set; } = "";
    public string ClientName { get; set; } = "";
}

public sealed class TaskTemplate
{
    public int Id { get; set; }
    public TemplateKind Kind { get; set; }
    public string ClientName { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string Description { get; set; } = "";
    public int DefaultMinutes { get; set; }
    public int? MinMinutes { get; set; }
    public int? MaxMinutes { get; set; }
    /// <summary>Days for Weekly templates; Daily templates use working days.</summary>
    public WeekDays Days { get; set; } = WeekDays.Workdays;
    public TimeOnly? FixedStart { get; set; }
    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public bool Active { get; set; } = true;
    /// <summary>For dependency rules: keyword in a same-day task of the same client that triggers this template.</summary>
    public string? TriggerKeyword { get; set; }
    /// <summary>Minimum days between suggestions of this additional template for the same client.</summary>
    public int MinDaysBetween { get; set; }

    public bool AppliesTo(DateOnly date) =>
        Active && (ValidFrom is null || date >= ValidFrom) && (ValidTo is null || date <= ValidTo) &&
        Days.Contains(date.DayOfWeek);
}

[Flags]
public enum WeekDays
{
    None = 0, Monday = 1, Tuesday = 2, Wednesday = 4, Thursday = 8, Friday = 16, Saturday = 32, Sunday = 64,
    Workdays = Monday | Tuesday | Wednesday | Thursday | Friday,
}

public static class WeekDaysExtensions
{
    public static WeekDays ToFlag(this DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => WeekDays.Monday,
        DayOfWeek.Tuesday => WeekDays.Tuesday,
        DayOfWeek.Wednesday => WeekDays.Wednesday,
        DayOfWeek.Thursday => WeekDays.Thursday,
        DayOfWeek.Friday => WeekDays.Friday,
        DayOfWeek.Saturday => WeekDays.Saturday,
        _ => WeekDays.Sunday,
    };

    public static bool Contains(this WeekDays days, DayOfWeek d) => (days & d.ToFlag()) != 0;
}

public sealed class CalendarException
{
    public int Id { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public DayKind Kind { get; set; }
    public int? TargetMinutesOverride { get; set; }
    public string? Reason { get; set; }
}

public sealed class WorkDay
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }
    public int TargetMinutes { get; set; }
    public WorkDayStatus Status { get; set; } = WorkDayStatus.Draft;
    public int CurrentVersion { get; set; }
    public bool TemplatesApplied { get; set; }
    public uint RowVersion { get; set; }
    public List<WorkEntry> Entries { get; set; } = [];
    public List<TimesheetRevision> Revisions { get; set; } = [];

    public void TransitionTo(WorkDayStatus next)
    {
        if (!WorkDayStateMachine.CanTransition(Status, next))
            throw new InvalidOperationException($"Недопустимый переход {Status} → {next}");
        Status = next;
    }

    /// <summary>Any draft change moves the day back to Draft (or RevisionRequired if it was already synced).</summary>
    public void MarkChanged()
    {
        Status = Status switch
        {
            WorkDayStatus.Synced or WorkDayStatus.PartiallySynced or WorkDayStatus.SyncFailed => WorkDayStatus.RevisionRequired,
            WorkDayStatus.AwaitingApproval => WorkDayStatus.Draft,
            _ => Status,
        };
    }
}

public sealed class WorkEntry
{
    public int Id { get; set; }
    public int WorkDayId { get; set; }
    public WorkDay? WorkDay { get; set; }
    public int? ProjectId { get; set; }
    public CatalogProject? Project { get; set; }
    public int? TaskId { get; set; }
    public int? TemplateId { get; set; }
    public TaskTemplate? Template { get; set; }
    public string? RawClient { get; set; }
    public string Description { get; set; } = "";
    public int? DurationSeconds { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public EntrySource Source { get; set; }
    public DurationSource DurationSource { get; set; }
    public EntryStatus Status { get; set; }
    /// <summary>Clockify id after sync, or id of a manual Clockify entry (Source=ClockifyImport).</summary>
    public string? ExternalId { get; set; }
    /// <summary>True for an active (running) Clockify timer.</summary>
    public bool IsRunning { get; set; }
    public string? ClarificationNote { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    /// <summary>"{templateId}:{client}" for template occurrences; unique per day (no duplicates of recurring/suggested templates).</summary>
    public string? OccurrenceKey { get; set; }

    /// <summary>Only the bot's own entries count: by design, what is already in Clockify is not read or counted.</summary>
    public bool CountsTowardsTotal =>
        !IsRunning && Source != EntrySource.ClockifyImport && Status is EntryStatus.Draft or EntryStatus.AssumedRecurring or EntryStatus.Confirmed or EntryStatus.Synced or EntryStatus.Failed;

    public bool IsActive => Status is not EntryStatus.Cancelled;

    public bool IsManualClockify => Source == EntrySource.ClockifyImport;
}

public sealed class TimesheetRevision
{
    public int Id { get; set; }
    public int WorkDayId { get; set; }
    public WorkDay? WorkDay { get; set; }
    public int Version { get; set; }
    public string PayloadHash { get; set; } = "";
    public RevisionStatus Status { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    public long? ApprovedBy { get; set; }
    public long? TelegramMessageId { get; set; }
    public List<TimesheetRevisionEntry> Entries { get; set; } = [];
}

/// <summary>Immutable snapshot of one entry as it was shown/approved.</summary>
public sealed class TimesheetRevisionEntry
{
    public int Id { get; set; }
    public int RevisionId { get; set; }
    public int WorkEntryId { get; set; }
    public int Number { get; set; }
    public string? ProjectExternalId { get; set; }
    public string? TaskExternalId { get; set; }
    public string ProjectDisplay { get; set; } = "";
    public string Description { get; set; } = "";
    public int DurationSeconds { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public bool Billable { get; set; }
    public bool IsManualClockify { get; set; }
    public DurationSource DurationSource { get; set; }
    /// <summary>Planned change to Clockify (null = no change needed).</summary>
    public SyncOperationType? Operation { get; set; }
    public string? ExistingExternalId { get; set; }
}

public sealed class IncomingMessage
{
    public long Id { get; set; }
    public long UpdateId { get; set; }
    public long? MessageId { get; set; }
    public string Kind { get; set; } = "";
    public string? Text { get; set; }
    public string Status { get; set; } = "Received";
    public string? Error { get; set; }
    public DateTime ReceivedUtc { get; set; }
}

public sealed class OutboxMessage
{
    public long Id { get; set; }
    public Guid OperationId { get; set; }
    public int RevisionId { get; set; }
    public int RevisionEntryId { get; set; }
    public int WorkEntryId { get; set; }
    public SyncOperationType Type { get; set; }
    public string Payload { get; set; } = "";
    public string? ExternalId { get; set; }
    /// <summary>For Update/Delete: fingerprint of the Clockify entry when the change was approved.</summary>
    public string? ExpectedRemoteFingerprint { get; set; }
    public OutboxStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTime? NextAttemptUtc { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public bool Started { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class ClockifySyncLog
{
    public long Id { get; set; }
    public Guid OperationId { get; set; }
    public int RevisionEntryId { get; set; }
    public int Attempt { get; set; }
    public string Status { get; set; } = "";
    public string? ExternalId { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Unique key guarantees each notification (type/date/version) is delivered once.</summary>
public sealed class NotificationLog
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public DateTime SentUtc { get; set; }
}

/// <summary>A pending action awaiting confirmation by button (template changes etc.).</summary>
public sealed class PendingAction
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Payload { get; set; } = "";
    public bool Consumed { get; set; }
    public DateTime CreatedUtc { get; set; }
}
