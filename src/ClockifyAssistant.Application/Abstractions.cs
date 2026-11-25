using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace ClockifyAssistant.Application;

public interface IAppDbContext
{
    DbSet<UserSettings> UserSettings { get; }
    DbSet<CatalogClient> Clients { get; }
    DbSet<CatalogProject> Projects { get; }
    DbSet<CatalogTask> Tasks { get; }
    DbSet<ProjectAlias> Aliases { get; }
    DbSet<TaskTemplate> Templates { get; }
    DbSet<CalendarException> CalendarExceptions { get; }
    DbSet<WorkDay> WorkDays { get; }
    DbSet<WorkEntry> WorkEntries { get; }
    DbSet<TimesheetRevision> Revisions { get; }
    DbSet<TimesheetRevisionEntry> RevisionEntries { get; }
    DbSet<IncomingMessage> IncomingMessages { get; }
    DbSet<OutboxMessage> Outbox { get; }
    DbSet<ClockifySyncLog> SyncLogs { get; }
    DbSet<NotificationLog> Notifications { get; }
    DbSet<PendingAction> PendingActions { get; }
    DatabaseFacade Database { get; }
    Task<int> SaveChangesAsync(CancellationToken ct = default);
}

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

// ---------- Clockify ----------

public sealed record ClockifyUser(string Id, string Name, string? ActiveWorkspace, string? DefaultWorkspace);
public sealed record ClockifyWorkspaceDto(string Id, string Name);
public sealed record ClockifyClientDto(string Id, string Name, bool Archived);
public sealed record ClockifyProjectDto(string Id, string Name, string? ClientId, string? ClientName, bool Billable, bool Archived);
public sealed record ClockifyTaskDto(string Id, string Name, string Status);
public sealed record ClockifyTimeEntryDto(string Id, string? Description, string? ProjectId, string? TaskId, bool Billable, DateTime Start, DateTime? End);
public sealed record ClockifyTimeEntryRequest(DateTime Start, DateTime End, string Description, string? ProjectId, string? TaskId, bool Billable);

public interface IClockifyApi
{
    bool IsConfigured { get; }
    Task<ClockifyUser> GetCurrentUserAsync(CancellationToken ct);
    Task<IReadOnlyList<ClockifyWorkspaceDto>> GetWorkspacesAsync(CancellationToken ct);
    Task<IReadOnlyList<ClockifyClientDto>> GetClientsAsync(string workspaceId, CancellationToken ct);
    Task<IReadOnlyList<ClockifyProjectDto>> GetProjectsAsync(string workspaceId, CancellationToken ct);
    Task<IReadOnlyList<ClockifyTaskDto>> GetTasksAsync(string workspaceId, string projectId, CancellationToken ct);
    Task<IReadOnlyList<ClockifyTimeEntryDto>> GetTimeEntriesAsync(string workspaceId, string userId, DateTime startUtc, DateTime endUtc, CancellationToken ct);
    Task<ClockifyTimeEntryDto?> GetTimeEntryAsync(string workspaceId, string entryId, CancellationToken ct);
    Task<ClockifyTimeEntryDto> CreateTimeEntryAsync(string workspaceId, ClockifyTimeEntryRequest request, CancellationToken ct);
    Task<ClockifyTimeEntryDto> UpdateTimeEntryAsync(string workspaceId, string entryId, ClockifyTimeEntryRequest request, CancellationToken ct);
    Task DeleteTimeEntryAsync(string workspaceId, string entryId, CancellationToken ct);
}

public sealed class ClockifyApiException(int statusCode, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    /// <summary>0 = network error/timeout (response unknown).</summary>
    public bool IsTransient => StatusCode is 0 or 429 or >= 500;
    public bool IsAuth => StatusCode is 401 or 403;
}

// ---------- AI ----------

public enum UserIntent
{
    AddTasks, UpdateTask, DeleteTask, ViewTimesheet, ApproveTimesheet, RejectTimesheet, SetDayOff,
    UpdateTemplate, ChangeWorkingHours, ViewHistory, Unknown,
}

public sealed record ParsedTask(
    string? Client, string? Project, string Description, int? DurationMinutes, bool DurationIsEstimated, string? Date);

public sealed record ParsedMessage(
    UserIntent Intent,
    IReadOnlyList<ParsedTask> Tasks,
    int? TaskNumber,
    int? DurationMinutes,
    string? NewDescription,
    string? Date,
    string? DateTo,
    string? DayOffKind,
    IReadOnlyList<string> Clarifications);

public sealed record ParseContext(DateOnly Today, IReadOnlyList<string> KnownClients, IReadOnlyList<string> CurrentEntries);

public interface IUserIntentParser
{
    bool IsConfigured { get; }
    Task<ParsedMessage> ParseAsync(string text, ParseContext context, CancellationToken ct);
}

public interface IVoiceTranscriptionService
{
    Task<string> TranscribeAsync(Stream audio, string fileName, CancellationToken ct);
}

// ---------- Telegram output ----------

public sealed record Button(string Text, string Data);

/// <param name="MainMenu">Attach the persistent bottom keyboard (used when the message has no inline buttons).</param>
public sealed record BotReply(string Text, IReadOnlyList<IReadOnlyList<Button>>? Buttons = null, bool MainMenu = false)
{
    public static readonly string[][] MenuLayout = [[MenuToday, MenuSummary], [MenuOtherDay]];

    public const string MenuToday = "📋 Сегодня";
    public const string MenuSummary = "✅ Сводка";
    public const string MenuOtherDay = "📅 Другой день";

    public static implicit operator BotReply(string text) => new(text);
}

public interface INotifier
{
    /// <summary>Sends to the allowed user's private chat. Returns message id of the last chunk, or null if no chat known.</summary>
    Task<long?> SendAsync(BotReply reply, CancellationToken ct);
}
