namespace BackupManager.Models;

public enum ServiceType
{
    Postgres = 0,
    MinIO = 1,
    MySql = 2,
    MariaDb = 3,
    MongoDb = 4,
    Redis = 5,
    SqlServer = 6,
    Oracle = 7,
    Linux = 8,
}

public enum RunStatus
{
    Running = 0,
    Success = 1,
    Failed = 2,
    Cancelled = 3,
}

public enum RunTrigger
{
    Scheduled = 0,
    Manual = 1,
    Upload = 2,
}

public class BackupService
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public ServiceType Type { get; set; }

    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    public string? ProtectedPassword { get; set; }

    public string? Database { get; set; }
    public string? Items { get; set; }
    public bool UseSsl { get; set; }
    public string? ToolPath { get; set; }
    public string? ExtraArgs { get; set; }
    public string? ServerFolder { get; set; }

    public int IntervalHours { get; set; } = 24;
    public int RetentionCount { get; set; } = 3;
    public bool Enabled { get; set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime? NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }
}

public class BackupRun
{
    public int Id { get; set; }
    public int ServiceId { get; set; }
    public BackupService? Service { get; set; }

    public RunStatus Status { get; set; }
    public RunTrigger Trigger { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    public string? FileName { get; set; }
    public string? OriginalFileName { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }

    public long? RawBytes { get; set; }
    public long? SourceBytes { get; set; }

    public string? Message { get; set; }
    public string? Details { get; set; }

    public bool FileDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeleteReason { get; set; }

    public TimeSpan? Duration => FinishedAt is { } f ? f - StartedAt : null;
    public bool IsAvailable => Status == RunStatus.Success && !FileDeleted && FileName != null;
}
