# Design Document

## Overview

Local Disk Backup Manager is a single-machine web application that inspects the local filesystem (including external disks and mounts), finds duplicate files, and backs selected folders up one-way to AWS S3. A dashboard shows the state of background work in real time.

### Key Decisions

| Decision | Choice | Reason |
|---|---|---|
| Deployment | One process per machine, installed as a Windows Service or a systemd unit | One machine per dashboard, no agents or central server needed. |
| Backend | ASP.NET Core (.NET LTS), minimal APIs, `BackgroundService` workers | Matches your stack preference. One host serves the API, the workers, and the static UI. |
| Frontend | React + Vite SPA, served as static files by the backend | One deployable. Vite dev server is used only during development. |
| Live updates | SignalR (WebSocket with fallback) | Pushes job progress to the dashboard without polling. |
| Persistence | SQLite (EF Core) | 30-50 GB and thousands of files fit easily. No database server to install. |
| Job engine | Custom persistent job queue on SQLite plus Cronos for cron schedules | Jobs survive restarts and resume. Hangfire has weak SQLite support, and Quartz adds more than needed. |
| Upload | AWS SDK for .NET, multipart upload with persisted upload IDs | Resumable at part level. |
| Bucket policy | Versioning on, upload as `STANDARD`, lifecycle moves to `STANDARD_IA` | Matches the tiering you described. |
| Encryption | SSE-S3 by default, optional client-side encryption | See [Encryption](#encryption-and-decryption). |
| Alerts | Notifier abstraction with SNS and Telegram providers | SNS fits AWS. Telegram is quicker to set up. |
| Security | Single user, binds to `localhost` by default, password login | No sharing needed. |

### Scope

In scope: disk and mount discovery, folder scanning, duplicate detection, backup rules, one-way sync to S3, scheduling, resumable background jobs, dashboard, alerts, restore of encrypted objects.

Out of scope: multi-machine agents, multi-user access, two-way sync, Glacier tiers (can be added later as a lifecycle option), sharing.

## Architecture

```mermaid
flowchart LR
    subgraph Browser
        UI[React + Vite SPA]
    end

    subgraph Host["Single .NET host (Windows Service / systemd)"]
        API[REST API + SignalR Hub]
        Auth[Auth middleware]
        Sched[Scheduler]
        Watch[File Watcher]
        Queue[(Job Queue)]
        Runner[Job Runner]
        Scan[Scanner]
        Dedup[Duplicate Analyzer]
        Plan[Sync Planner]
        Up[S3 Uploader]
        Notif[Notifier]
        DB[(SQLite)]
    end

    FS[(Local disks and mounts)]
    S3[(AWS S3 bucket)]
    SNS[AWS SNS]
    TG[Telegram Bot API]

    UI <-->|HTTPS / WebSocket| API
    API --> Auth
    API --> DB
    Sched --> Queue
    Watch --> Queue
    API --> Queue
    Queue <--> DB
    Queue --> Runner
    Runner --> Scan
    Runner --> Dedup
    Runner --> Plan
    Runner --> Up
    Scan --> FS
    Dedup --> FS
    Up --> FS
    Up --> S3
    Runner --> API
    Runner --> Notif
    Notif --> SNS
    Notif --> TG
```

### Job Lifecycle and Resume

All long-running work is a job row in SQLite. Workers claim jobs, write progress checkpoints, and mark jobs complete. On startup, any job left in `Running` is moved back to `Queued` and continues from its checkpoint.

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Running: worker claims
    Running --> Paused: user pauses
    Paused --> Queued: user resumes
    Running --> Queued: host restarted (resume from checkpoint)
    Running --> Succeeded
    Running --> Failed: retries exhausted
    Running --> Cancelled: user cancels
    Failed --> Queued: user retries
    Succeeded --> [*]
    Cancelled --> [*]
```

### Backup Run Flow

```mermaid
sequenceDiagram
    participant T as Trigger (schedule / manual / watcher)
    participant Q as Job Queue
    participant R as Job Runner
    participant S as Scanner
    participant P as Sync Planner
    participant U as S3 Uploader
    participant N as Notifier
    participant UI as Dashboard

    T->>Q: enqueue BackupJob(ruleId)
    Q->>R: claim job
    R->>S: scan rule roots
    S-->>R: file index updates (size, mtime, hash if changed)
    R->>P: compare file index with remote manifest
    P-->>R: plan (upload, delete, skip)
    loop each planned item
        R->>U: upload (multipart, resumable)
        U-->>R: checkpoint (part etags, object version id)
        R-->>UI: progress event via SignalR
    end
    R->>N: summary or failure alert
    R-->>Q: mark Succeeded / Failed
```

## Components and Interfaces

### Disk Discovery

- **Responsibility:** list volumes and mounts, flag likely external ones, report capacity and free space.
- **Linux:** parse `/proc/self/mountinfo` and `/sys/block/*/removable`. Ignore pseudo filesystems (`proc`, `tmpfs`, `overlay`, and similar).
- **Windows:** use `DriveInfo` plus a WMI query (`Win32_DiskDrive.InterfaceType == USB`) to flag external drives. Drive type alone is unreliable for USB hard disks, so the user can also mark a volume as external manually.
- **Identity:** each volume is tracked by volume serial or filesystem UUID, not by drive letter or mount path, so a disk that returns under a different letter keeps its rules.
- **Interface:** `IVolumeProvider.ListVolumesAsync()` with one implementation per OS, chosen at startup.

### Scanner

- Walks a root path, skips excluded globs, and does not follow symlinks or junctions by default.
- Stores `path`, `size`, `mtime`, and `attributes` in the file index. A file is re-hashed only when `size` or `mtime` changed since the last scan.
- Checkpoints the last completed directory so a scan can resume.
- Handles access-denied and locked files by recording a per-file warning and continuing.

### Duplicate Analyzer

Duplicates are found with a staged pipeline so most files are never fully read:

1. Group by file size. Unique sizes cannot be duplicates.
2. Within each group, hash the first and last 64 KB.
3. Within each remaining group, compute a full SHA-256.
4. Files with equal SHA-256 form a duplicate set.

The analyzer reports duplicate sets and reclaimable space. It never deletes local files. Its output feeds the planner so identical content is uploaded once (see [Backup Rules and Deduplication](#backup-rules-and-deduplication)).

### Backup Rules and Deduplication

A **backup rule** has source roots, include/exclude globs, a schedule, a watcher toggle, and a destination prefix.

Because the main concern is duplicates, the S3 layout is content-addressed with a manifest:

- `data/<sha256-prefix>/<sha256>`: object holding file content, stored once per unique content.
- `manifest/<rule-id>/<snapshot>.json`: maps original relative paths to content hashes.

This stores identical files once even when they sit at different paths. The tradeoff: browsing S3 by original folder names is not possible without the manifest. The alternative is a path-mirrored layout (`<rule>/<relative path>`), which is easy to browse in the S3 console but uploads duplicates separately. The decision is listed under [Open Questions](#open-questions).

### Sync Planner

Compares the local file index with the remote manifest and produces a plan:

- **Upload:** content hash not yet present in S3.
- **Reference only:** hash already in S3, only the manifest entry changes.
- **Delete:** a content object is no longer referenced by any manifest entry. Deletion is staged: the planner marks it, and the delete happens after a configurable grace period so an accidentally unmounted disk does not wipe the backup.
- **Safety stop:** if a rule's root is missing or the plan would delete more than a configurable percentage of objects, the job stops in `Failed` with an alert instead of deleting.

### S3 Uploader

- Uses multipart upload above a size threshold. Part ETags and the upload ID are persisted after each part, so a restart continues from the last completed part.
- First upload uses storage class `STANDARD`.
- Retries with exponential backoff and jitter. Respects a configurable bandwidth limit and concurrency limit.
- Records the returned `VersionId` and verifies integrity with a SHA-256 checksum sent in the request.
- Aborts stale multipart uploads when a job is cancelled.

### Bucket Setup (Lifecycle and Versioning)

A **Bucket Setup** step in the app applies and checks this configuration:

| Setting | Value |
|---|---|
| Versioning | Enabled |
| Transition | `STANDARD` to `STANDARD_IA` after 30 days (the minimum S3 allows) |
| Noncurrent versions | Keep the 3 newest noncurrent versions, expire older ones (`NewerNoncurrentVersions = 3`) |
| Incomplete multipart uploads | Abort after 7 days |
| Expired delete markers | Remove |
| Public access | Block all |

Notes that affect cost: `STANDARD_IA` bills a 30-day minimum per object and, by default, lifecycle rules do not transition objects under 128 KB. Many small files therefore stay in `STANDARD`, which is usually the cheaper outcome. Glacier Instant Retrieval is a possible later option for old, rarely read data.

### Encryption and Decryption

Three options, selectable per backup rule:

| Option | Where encryption happens | Decrypt | Key management |
|---|---|---|---|
| **SSE-S3 (default)** | S3 | Automatic on download with valid AWS credentials | None |
| SSE-KMS | S3 with your KMS key | Automatic with KMS permission | KMS key policy |
| Client-side (optional) | In the app, before upload | Only by this app or the bundled `restore` command, with your key | You hold the key |

For client-side encryption the app uses AES-256-GCM in fixed-size chunks (streaming, resumable per chunk) with a random per-file key wrapped by a master key. The master key is generated once, shown to you for offline storage, and kept on the machine protected by DPAPI on Windows or a file with `0600` permission on Linux.

**How decryption works:** the Restore page, or the CLI command `backup-manager restore --object <key> --out <path>`, downloads the object, reads the wrapped file key from the object header, unwraps it with the master key, and streams the plaintext to disk. If the master key is lost, client-side encrypted data cannot be recovered. This is why SSE-S3 is the default.

Client-side encryption changes dedup behavior: the S3 ETag no longer matches the file content, so the app stores the plaintext SHA-256 in the manifest and uses a keyed hash (HMAC-SHA-256) for the object name so S3 object names do not reveal file content.

### Scheduler and Watcher

- **Scheduler:** cron expressions evaluated by Cronos in the host time zone. Missed runs (host was off) run once at startup if the rule enables catch-up.
- **Manual:** `POST /api/rules/{id}/run`.
- **Watcher:** `FileSystemWatcher` per root, debounced. Events enqueue a single coalesced incremental job. A periodic reconciliation scan covers dropped events, which are common on network and removable volumes.

### Notifier

`INotifier.SendAsync(AlertMessage)` with two providers, both optional and independently configurable.

| Provider | Setup effort | Notes |
|---|---|---|
| **Telegram** | About 5 minutes. Create a bot with `@BotFather`, copy the bot token, send the bot a message, read your chat ID from `getUpdates`. | One HTTPS call per alert. Free, instant mobile push. |
| **SNS** | Create a topic, subscribe an email address, confirm the email. Needs `sns:Publish` on the topic. | Stays inside AWS. Email delivery is slower and plainer. |

Alerts are sent on job failure, on safety stops, on a repeated skipped schedule, and optionally on success with a summary. Repeated identical alerts are throttled.

### API and Real-Time Channel

| Area | Endpoints (summary) |
|---|---|
| Auth | `POST /api/auth/login`, `POST /api/auth/logout` |
| Volumes | `GET /api/volumes`, `POST /api/volumes/{id}/mark-external` |
| Browse | `GET /api/fs?path=` |
| Scans and duplicates | `POST /api/scans`, `GET /api/duplicates?scanId=` |
| Backup rules | `GET/POST/PUT/DELETE /api/rules`, `POST /api/rules/{id}/run` |
| Jobs | `GET /api/jobs`, `GET /api/jobs/{id}`, `POST /api/jobs/{id}/pause\|resume\|cancel\|retry` |
| Bucket | `GET /api/bucket/status`, `POST /api/bucket/apply-lifecycle` |
| Restore | `POST /api/restore` |
| Settings | `GET/PUT /api/settings`, `POST /api/notifications/test` |

SignalR hub `/hubs/jobs` emits `JobUpdated`, `JobProgress` (bytes, files, current file, rate, ETA), `LogAppended`, and `VolumeChanged`.

### Dashboard Screens

- **Overview:** volumes and free space, running jobs, last backup status per rule, next scheduled runs.
- **Jobs:** live progress, pause/resume/cancel/retry, per-job logs and file-level errors.
- **Disks and Browser:** volume list, folder tree with size, file index search.
- **Duplicates:** duplicate sets, reclaimable space, open location.
- **Backup Rules:** edit sources, excludes, schedule, encryption, and a dry-run preview.
- **Bucket:** versioning and lifecycle status, apply button, estimated monthly cost.
- **Restore:** browse the manifest and download or decrypt a file.
- **Settings:** AWS profile, notifications, auth, bandwidth limits.

## Data Models

```mermaid
erDiagram
    VOLUME ||--o{ BACKUP_RULE_ROOT : contains
    BACKUP_RULE ||--o{ BACKUP_RULE_ROOT : has
    BACKUP_RULE ||--o{ JOB : triggers
    JOB ||--o{ JOB_EVENT : logs
    JOB ||--o{ JOB_ITEM : processes
    FILE_ENTRY }o--|| VOLUME : on
    FILE_ENTRY }o--o| CONTENT_OBJECT : "hash maps to"
    CONTENT_OBJECT ||--o{ UPLOAD_SESSION : "uploaded via"
```

| Table | Key fields |
|---|---|
| `Volume` | `Id`, `FsUuid`, `Label`, `MountPath`, `IsExternal`, `TotalBytes`, `FreeBytes`, `LastSeenAt` |
| `FileEntry` | `Id`, `VolumeId`, `RelPath`, `Size`, `MTimeUtc`, `QuickHash`, `Sha256`, `LastScannedAt`, `IsDeleted` |
| `BackupRule` | `Id`, `Name`, `Includes`, `Excludes`, `Cron`, `WatchEnabled`, `CatchUp`, `EncryptionMode`, `DestPrefix` |
| `BackupRuleRoot` | `RuleId`, `VolumeId`, `RelRoot` |
| `ContentObject` | `Sha256`, `S3Key`, `Size`, `StorageClass`, `VersionId`, `UploadedAt`, `RefCount`, `PendingDeleteAt` |
| `UploadSession` | `Id`, `ContentSha256`, `UploadId`, `PartSize`, `CompletedParts` (JSON), `UpdatedAt` |
| `Job` | `Id`, `Type`, `RuleId`, `State`, `Trigger`, `Checkpoint` (JSON), `Attempt`, `Progress` (JSON), `CreatedAt`, `StartedAt`, `FinishedAt`, `Error` |
| `JobItem` | `JobId`, `FileEntryId`, `Action`, `State`, `Error` |
| `JobEvent` | `JobId`, `At`, `Level`, `Message` |
| `Setting` | `Key`, `Value` (secrets stored through ASP.NET Core Data Protection) |

The SQLite database is itself backed up to the bucket after each successful run so that the manifest and the file index can be rebuilt on a new machine.

## Security

- The host listens on `127.0.0.1` by default. LAN access is opt-in and requires TLS.
- Single user with a password hashed using Argon2id or PBKDF2, cookie session, anti-forgery protection, and login rate limiting.
- The AWS identity is a dedicated IAM user or role limited to one bucket (`s3:PutObject`, `s3:GetObject`, `s3:ListBucket`, `s3:DeleteObject*`, `s3:AbortMultipartUpload`, `s3:ListBucketMultipartUploads`, bucket lifecycle and versioning calls) and `sns:Publish` on one topic. Credentials come from a named AWS profile or environment variables, never from the repository.
- Filesystem browsing is restricted to configured volumes and rule roots. Path inputs are normalized to block traversal.
- Secrets (bot token, master key) are protected with Data Protection or OS facilities and are never written to logs.

## Error Handling

| Situation | Behavior |
|---|---|
| Disk disconnected or root missing | Job stops with a safety-stop failure, no deletes are planned, alert is sent. The next run proceeds when the volume returns. |
| File locked, unreadable, or changed during hashing | Item marked failed with a reason, retried next run, job continues. |
| Network or S3 throttling (5xx, 503 SlowDown) | Exponential backoff with jitter, then item failure after the retry limit. |
| Expired or invalid AWS credentials | Job fails fast with a clear message and alert. No retry loop. |
| Host crash or restart | Running jobs return to `Queued` and resume from checkpoint and persisted multipart state. |
| Upload checksum mismatch | Part is re-uploaded. A repeated mismatch fails the item. |
| Mass-delete plan above threshold | Job stops before any delete and asks for confirmation in the dashboard. |
| Notification provider failure | Logged and shown in the dashboard. It never fails the backup job. |
| SQLite lock contention | Single-writer pattern with WAL mode and short transactions. |

## Testing Strategy

- **Unit tests (xUnit):** planner decisions, lifecycle XML/JSON generation, cron and catch-up logic, glob matching, path normalization, volume parsing (fixture `mountinfo` and WMI outputs).
- **Property-based tests (FsCheck):** suited to the dedup pipeline, the planner, content-addressed naming, and the chunked encryption format (encrypt then decrypt returns the original bytes). See Correctness Properties below. Each property is one FsCheck test with at least 100 iterations.
- **Integration tests:** S3 behavior against a local S3-compatible service (MinIO or LocalStack) in Testcontainers: multipart resume after killing the process, versioning, lifecycle application. Real S3 is covered by one manual smoke test.
- **API tests:** `WebApplicationFactory` for endpoints, auth, and SignalR events.
- **Frontend tests:** Vitest and React Testing Library for components, Playwright for a few end-to-end flows (login, create rule, run job, see progress).
- **Cross-platform CI:** run the suite on Windows and Linux runners because volume discovery and path handling differ.
- **Manual checks:** unplug an external disk mid-backup, kill the host mid-upload, and confirm resume and no accidental deletes.

## Correctness Properties

*A property is a statement that must hold for all valid inputs. Each property below maps to one property-based test written with FsCheck (xUnit integration), run for at least 100 iterations. Criteria that depend on hardware, the UI, S3, or the OS are covered by the example, integration, and smoke tests listed in the Testing Strategy.*

### Property 1: Pseudo filesystems are never listed

For any generated mount table, the Linux Volume list contains no entry whose filesystem type is a pseudo filesystem, and contains every other entry.

**Validates: Requirements 1.2**

### Property 2: Rules follow the volume identifier

For any Backup_Rule bound to a Volume identifier and any new mount path for that Volume, resolving the rule's roots returns the new path.

**Validates: Requirements 1.3, 1.4**

### Property 3: Scan index matches the filesystem

For any generated directory tree and exclude patterns, after a scan the non-deleted File_Entries equal the set of non-excluded files with their size and modification time, and entries for removed files are marked deleted.

**Validates: Requirements 2.1, 2.2, 2.6**

### Property 4: Unchanged files are not re-hashed

For any File_Entry whose size and modification time are unchanged, a rescan keeps its stored hashes and performs no content read.

**Validates: Requirements 2.4**

### Property 5: Interrupted scans equal uninterrupted scans

For any directory tree and any interruption point, interrupting a scan and resuming it yields the same index as an uninterrupted scan.

**Validates: Requirements 2.7**

### Property 6: Duplicate sets equal content groups

For any generated set of files, the Duplicate_Analyzer's sets equal the groups obtained by a reference model that hashes every file with SHA-256, and no set contains files with different content.

**Validates: Requirements 3.2, 3.3, 3.4**

### Property 7: Reclaimable bytes formula

For any Duplicate_Set with `n` files of size `s`, the reported reclaimable bytes equal `s * (n - 1)`, and the total equals the sum over all sets.

**Validates: Requirements 3.5**

### Property 8: Duplicate analysis does not change local files

For any directory tree, the tree contents and metadata are identical before and after duplicate analysis.

**Validates: Requirements 3.6**

### Property 9: Backup rule round trip and validation

For any valid Backup_Rule, saving and loading returns an equal rule. For any invalid cron string, saving is rejected and names the cron field.

**Validates: Requirements 4.1, 4.2**

### Property 10: Dry run has no side effects

For any local index and remote state, a dry run returns a Sync_Plan and the recorded S3 operations are empty.

**Validates: Requirements 4.4**

### Property 11: Planner uploads each missing hash exactly once

For any local index and remote content set, the set of planned uploads equals the distinct local hashes missing from the remote set, each appearing once, and every other local hash has a Manifest-only action.

**Validates: Requirements 5.1, 5.2, 5.3**

### Property 12: Manifest completeness and path normalization

For any set of non-deleted File_Entries, the Manifest contains exactly one entry per file mapping its forward-slash relative path to its content hash, and serializing then parsing the Manifest returns an equal Manifest.

**Validates: Requirements 5.4, 14.4**

### Property 13: Deletion marking follows references

For any sequence of Manifest states and a fake clock, a Content_Object is marked for deletion at `t + Grace_Period` when it becomes unreferenced, the mark clears if it is referenced again, and it is deleted only when the Grace_Period has elapsed while still unreferenced.

**Validates: Requirements 5.5, 5.6, 5.7**

### Property 14: Mass-delete threshold stops the plan

For any Sync_Plan and threshold, if the share of planned deletes exceeds the threshold the planner returns a Safety_Stop with no executable delete, otherwise it returns the deletes.

**Validates: Requirements 5.9**

### Property 15: Retry backoff is bounded

For any attempt number and configuration, the retry delay is non-negative, does not exceed the maximum delay, and the number of attempts does not exceed the retry limit.

**Validates: Requirements 6.5**

### Property 16: Lifecycle configuration diff

For any pair of bucket configurations, the diff is empty when they are equal, and otherwise lists exactly the settings that differ.

**Validates: Requirements 7.6, 7.7**

### Property 17: Client-side encryption round trip

For any file content and Master_Key, encrypting with a random per-file key (wrapped by the Master_Key) and then decrypting returns the original bytes.

**Validates: Requirements 8.2, 8.3, 8.7**

### Property 18: Wrong key fails without output

For any encrypted object and any key different from the Master_Key, decryption fails with a key error and writes no output file.

**Validates: Requirements 8.8**

### Property 19: Keyed object names

For any file content and key, the object name is deterministic, equal for equal content, and different for different keys.

**Validates: Requirements 8.4**

### Property 20: Job state machine

For any sequence of Job operations, every resulting transition is one allowed by the Job state diagram, a Job found Running at startup becomes Queued, and a failed Job retried becomes Queued.

**Validates: Requirements 9.1, 9.2, 9.4, 9.5, 9.6, 9.7, 9.8, 9.9**

### Property 21: Concurrency limit

For any set of queued Jobs and concurrency limit `n`, the number of Running Jobs never exceeds `n`.

**Validates: Requirements 9.10**

### Property 22: Watcher coalescing

For any burst of filesystem events within the debounce interval for one Backup_Rule, exactly one incremental Job is enqueued.

**Validates: Requirements 10.3**

### Property 23: One active backup Job per rule

For any sequence of triggers for one Backup_Rule, at most one backup Job is Queued or Running at any time.

**Validates: Requirements 10.5**

### Property 24: Alert throttling

For any sequence of timestamped alerts, identical alerts within the throttle interval produce one delivery, and identical alerts spaced beyond the interval each produce a delivery.

**Validates: Requirements 12.8**

### Property 25: Password hashing

For any password, hashing it twice produces different hashes, and verification succeeds for the original password and fails for any other password.

**Validates: Requirements 13.5**

### Property 26: Secrets never appear in logs

For any generated secret value used in a run, the captured log output does not contain that value.

**Validates: Requirements 13.7**

### Property 27: Path confinement

For any generated path string, including traversal sequences, the path is accepted only if its normalized form lies under a known Volume or Backup_Rule root.

**Validates: Requirements 13.8**

## Requirement Traceability

| Requirement | Verified by |
|---|---|
| 1 Disk discovery | Properties 1, 2. Examples for 1.1, 1.5, 1.6, 1.7. |
| 2 Scanning | Properties 3, 4, 5. Examples for 2.3, 2.5. |
| 3 Duplicates | Properties 6, 7, 8. |
| 4 Rule management | Properties 9, 10. Examples for 4.3, 4.5. |
| 5 Sync planning | Properties 11, 12, 13, 14. Example for 5.8. |
| 6 Upload | Property 15. Integration tests for 6.1 to 6.4, 6.6 to 6.9. |
| 7 Bucket | Property 16. Integration test for 7.1 to 7.5. |
| 8 Encryption | Properties 17, 18, 19. Examples for 8.1, 8.5, 8.9. |
| 9 Jobs | Properties 20, 21. Integration test for 9.3. |
| 10 Scheduling | Properties 22, 23. Examples for 10.1, 10.2, 10.4, 10.6. |
| 11 Dashboard | Playwright and component tests. |
| 12 Alerts | Property 24. Examples for 12.1 to 12.7. |
| 13 Security | Properties 25, 26, 27. Examples for 13.1 to 13.4, 13.9. |
| 14 Cross-platform | Property 12 for 14.4. Smoke tests for 14.1 to 14.3. Integration test for 14.5. |

## Open Questions

1. **S3 layout:** content-addressed (stores duplicates once, needs the manifest to browse) or path-mirrored (easy to browse in the console, duplicates uploaded separately). The design assumes content-addressed because duplicate detection is your main concern.
2. **Local duplicate cleanup:** report only, or also offer a "delete duplicates" action with confirmation? The design assumes report only.
3. **Encryption default:** SSE-S3 only, or enable client-side encryption from the start? The design assumes SSE-S3 default with client-side optional.
4. **Delete grace period:** how many days between a file disappearing locally and its S3 content being removed? The design assumes a configurable value, with 7 days as the initial default.
