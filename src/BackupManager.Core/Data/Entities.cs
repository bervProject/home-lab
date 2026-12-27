namespace BackupManager.Core.Data;

// All timestamps are UTC. Enums are stored as strings so the database stays readable and reorder-safe.

public enum EncryptionMode { SseS3, SseKms, ClientSide }

public enum JobType { Scan, Duplicates, Backup, Restore }

public enum JobTrigger { Manual, Schedule, Watcher, CatchUp, Startup }

public enum JobState { Queued, Running, Paused, Succeeded, Failed, Cancelled }

public enum JobItemAction { Upload, ReferenceOnly, Delete, Skip }

public enum JobItemState { Pending, Running, Succeeded, Failed, Skipped }

public enum JobEventLevel { Debug, Information, Warning, Error }

public class Volume
{
    public long Id { get; set; }

    /// <summary>Volume serial or filesystem UUID. Stable across drive letter and mount path changes.</summary>
    public string FsUuid { get; set; } = "";
    public string Label { get; set; } = "";
    public string? MountPath { get; set; }
    public bool IsExternal { get; set; }
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public DateTime LastSeenAt { get; set; }

    public List<FileEntry> Files { get; set; } = [];
    public List<BackupRuleRoot> RuleRoots { get; set; } = [];
}

public class FileEntry
{
    public long Id { get; set; }
    public long VolumeId { get; set; }

    /// <summary>Path relative to the volume root, forward slashes.</summary>
    public string RelPath { get; set; } = "";
    public long Size { get; set; }
    public DateTime MTimeUtc { get; set; }

    /// <summary>Hash of the first and last 64 KB.</summary>
    public string? QuickHash { get; set; }
    public string? Sha256 { get; set; }
    public DateTime LastScannedAt { get; set; }
    public bool IsDeleted { get; set; }

    public Volume? Volume { get; set; }
}

public class BackupRule
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Includes { get; set; } = [];
    public List<string> Excludes { get; set; } = [];
    public string? Cron { get; set; }
    public bool WatchEnabled { get; set; }
    public bool CatchUp { get; set; }
    public EncryptionMode EncryptionMode { get; set; } = EncryptionMode.SseS3;
    public string DestPrefix { get; set; } = "";

    /// <summary>Skip .git, .hg and .svn folders during scans and watching.</summary>
    public bool SkipVcs { get; set; } = true;

    /// <summary>Apply .gitignore, .ignore and .dockerignore files during scans and watching.</summary>
    public bool RespectIgnoreFiles { get; set; } = true;

    public List<BackupRuleRoot> Roots { get; set; } = [];
    public List<Job> Jobs { get; set; } = [];
}

public class BackupRuleRoot
{
    public long RuleId { get; set; }
    public long VolumeId { get; set; }

    /// <summary>Root folder relative to the volume root, forward slashes. Empty means the volume root.</summary>
    public string RelRoot { get; set; } = "";

    public BackupRule? Rule { get; set; }
    public Volume? Volume { get; set; }
}

public class ContentObject
{
    /// <summary>Content hash (hex SHA-256), or the keyed hash name input for client-side encrypted rules.</summary>
    public string Sha256 { get; set; } = "";
    public string S3Key { get; set; } = "";
    public long Size { get; set; }
    public string StorageClass { get; set; } = "STANDARD";
    public string? VersionId { get; set; }
    public DateTime? UploadedAt { get; set; }
    public int RefCount { get; set; }

    /// <summary>Set to unreferenced time plus Grace_Period. Null when the object is referenced.</summary>
    public DateTime? PendingDeleteAt { get; set; }
}

public class UploadSession
{
    public long Id { get; set; }

    /// <summary>Hash of the content being uploaded. Indexed, not a foreign key: a session exists before its ContentObject row.</summary>
    public string ContentSha256 { get; set; } = "";
    public string UploadId { get; set; } = "";
    public long PartSize { get; set; }

    /// <summary>JSON array of completed parts (part number and ETag).</summary>
    public string CompletedParts { get; set; } = "[]";
    public DateTime UpdatedAt { get; set; }
}

public class Job
{
    public long Id { get; set; }
    public JobType Type { get; set; }
    public long? RuleId { get; set; }
    public JobState State { get; set; } = JobState.Queued;
    public JobTrigger Trigger { get; set; }

    /// <summary>JSON resume checkpoint.</summary>
    public string? Checkpoint { get; set; }
    public int Attempt { get; set; }

    /// <summary>JSON progress snapshot (bytes, files, current file, rate, ETA).</summary>
    public string? Progress { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Error { get; set; }

    public BackupRule? Rule { get; set; }
    public List<JobItem> Items { get; set; } = [];
    public List<JobEvent> Events { get; set; } = [];
}

public class JobItem
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public long FileEntryId { get; set; }
    public JobItemAction Action { get; set; }
    public JobItemState State { get; set; } = JobItemState.Pending;
    public string? Error { get; set; }

    public Job? Job { get; set; }
    public FileEntry? FileEntry { get; set; }
}

public class JobEvent
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public DateTime At { get; set; }
    public JobEventLevel Level { get; set; }
    public string Message { get; set; } = "";

    public Job? Job { get; set; }
}

/// <summary>Key/value setting. Secret values are protected by the settings store (task 2.2) before they reach this entity.</summary>
public class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
