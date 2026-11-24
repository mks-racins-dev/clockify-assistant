namespace ClockifyAssistant.Application;

public sealed class AppOptions
{
    public long AllowedTelegramUserId { get; set; }
    public string TimeZone { get; set; } = "Europe/Riga";
    /// <summary>Default target minutes per working day.</summary>
    public int TargetMinutes { get; set; } = 480;
    public TimeOnly WorkStart { get; set; } = new(8, 0);
    public TimeOnly WorkEnd { get; set; } = new(16, 0);
    /// <summary>Project used for client tasks when the user names only a client (matched by name in the catalog).</summary>
    public string DefaultClientProject { get; set; } = "Meta Ads";
    public string? ClockifyWorkspaceId { get; set; }
    public int MaxAudioBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxSyncAttempts { get; set; } = 6;
}
