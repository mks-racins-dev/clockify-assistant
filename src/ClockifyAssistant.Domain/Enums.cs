namespace ClockifyAssistant.Domain;

public enum DurationSource { Measured, UserEstimate, TemplateEstimate, Unknown }

public enum EntrySource { DailyTemplate, WeeklyTemplate, UserText, UserVoice, AdditionalTemplate, DependencyRule, ClockifyImport }

public enum EntryStatus { Draft, AssumedRecurring, Suggested, NeedsClarification, Confirmed, Synced, Failed, Cancelled }

public enum WorkDayStatus { Draft, AwaitingApproval, Approved, Syncing, Synced, PartiallySynced, SyncFailed, RevisionRequired }

public enum TemplateKind { Daily, Weekly, Additional }

public enum RevisionStatus { AwaitingApproval, Superseded, Approved, Cancelled }

public enum SyncOperationType { Create, Update, Delete }

public enum OutboxStatus { Pending, InProgress, Succeeded, Failed, NeedsManualReview, Cancelled }

public enum DayKind { Workday, DayOff, Vacation, SickLeave, Holiday, WeekendWork }
