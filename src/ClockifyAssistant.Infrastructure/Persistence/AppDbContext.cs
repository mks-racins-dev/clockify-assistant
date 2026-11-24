using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace ClockifyAssistant.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext
{
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<CatalogClient> Clients => Set<CatalogClient>();
    public DbSet<CatalogProject> Projects => Set<CatalogProject>();
    public DbSet<CatalogTask> Tasks => Set<CatalogTask>();
    public DbSet<ProjectAlias> Aliases => Set<ProjectAlias>();
    public DbSet<TaskTemplate> Templates => Set<TaskTemplate>();
    public DbSet<CalendarException> CalendarExceptions => Set<CalendarException>();
    public DbSet<WorkDay> WorkDays => Set<WorkDay>();
    public DbSet<WorkEntry> WorkEntries => Set<WorkEntry>();
    public DbSet<TimesheetRevision> Revisions => Set<TimesheetRevision>();
    public DbSet<TimesheetRevisionEntry> RevisionEntries => Set<TimesheetRevisionEntry>();
    public DbSet<IncomingMessage> IncomingMessages => Set<IncomingMessage>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<ClockifySyncLog> SyncLogs => Set<ClockifySyncLog>();
    public DbSet<NotificationLog> Notifications => Set<NotificationLog>();
    public DbSet<PendingAction> PendingActions => Set<PendingAction>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<UserSettings>().HasIndex(x => x.TelegramUserId).IsUnique();

        b.Entity<CatalogClient>().HasIndex(x => new { x.WorkspaceId, x.ExternalId }).IsUnique();
        b.Entity<CatalogProject>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.ExternalId }).IsUnique();
            e.HasMany(x => x.Tasks).WithOne().HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(x => x.DisplayName);
        });
        b.Entity<CatalogTask>().HasIndex(x => new { x.ProjectId, x.ExternalId }).IsUnique();
        b.Entity<ProjectAlias>().HasIndex(x => x.Alias).IsUnique();

        b.Entity<TaskTemplate>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Days).HasConversion<int>();
        });
        b.Entity<CalendarException>().Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);

        b.Entity<WorkDay>(e =>
        {
            e.HasIndex(x => x.Date).IsUnique();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.HasMany(x => x.Entries).WithOne(x => x.WorkDay).HasForeignKey(x => x.WorkDayId);
            e.HasMany(x => x.Revisions).WithOne(x => x.WorkDay).HasForeignKey(x => x.WorkDayId);
            if (Database.IsNpgsql()) e.Property(x => x.RowVersion).IsRowVersion(); // xmin optimistic concurrency
            else e.Ignore(x => x.RowVersion);
        });

        b.Entity<WorkEntry>(e =>
        {
            e.Property(x => x.Source).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.DurationSource).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Template).WithMany().HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.WorkDayId, x.OccurrenceKey }).IsUnique().HasFilter("\"OccurrenceKey\" IS NOT NULL");
            e.HasIndex(x => x.ExternalId);
            e.Ignore(x => x.CountsTowardsTotal);
            e.Ignore(x => x.IsActive);
            e.Ignore(x => x.IsManualClockify);
        });

        b.Entity<TimesheetRevision>(e =>
        {
            e.HasIndex(x => new { x.WorkDayId, x.Version }).IsUnique();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.HasMany(x => x.Entries).WithOne().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TimesheetRevisionEntry>(e =>
        {
            e.Property(x => x.Operation).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.DurationSource).HasConversion<string>().HasMaxLength(30);
        });

        b.Entity<IncomingMessage>().HasIndex(x => x.UpdateId).IsUnique();

        b.Entity<OutboxMessage>(e =>
        {
            e.HasIndex(x => x.OperationId).IsUnique();
            e.HasIndex(x => x.RevisionEntryId).IsUnique(); // re-approval can never create a second operation
            e.HasIndex(x => new { x.Status, x.NextAttemptUtc });
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
        });
        b.Entity<ClockifySyncLog>().HasIndex(x => x.OperationId);
        b.Entity<NotificationLog>().HasIndex(x => x.Key).IsUnique();
    }
}
