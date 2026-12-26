# Requirements Document

## Introduction

Local Disk Backup Manager is a single-machine web application that inspects local disks and mounts, finds duplicate files, and backs selected folders up one-way to an AWS S3 bucket. Backups run as resumable background jobs that the user monitors from a web dashboard. The application runs on Windows and Linux and serves one user.

These requirements describe the behavior already committed by the technical design, with the design's initial assumptions for its open questions: content-addressed S3 layout, report-only duplicate handling, SSE-S3 default encryption with optional client-side encryption, and a 7-day delete grace period.

## Glossary

- **Backup_Manager**: The single .NET host process that serves the API, the Dashboard, and the background workers.
- **Dashboard**: The React web interface served by the Backup_Manager.
- **Volume**: A local disk partition or mount identified by its volume serial or filesystem UUID.
- **External_Volume**: A Volume flagged as external, either by detection or by the user.
- **Volume_Provider**: The Backup_Manager component that lists Volumes for the current operating system.
- **Scanner**: The component that walks Backup_Rule roots and records File_Entries.
- **File_Entry**: An indexed record of one local file with its path, size, modification time, and hashes.
- **Duplicate_Analyzer**: The component that groups File_Entries with identical content.
- **Duplicate_Set**: A group of two or more File_Entries with the same SHA-256 hash.
- **Backup_Rule**: A user-defined configuration of source roots, include and exclude patterns, schedule, watcher toggle, encryption mode, and destination prefix.
- **Sync_Planner**: The component that compares the File_Entry index with the remote manifest and produces a Sync_Plan.
- **Sync_Plan**: A list of upload, reference-only, and delete actions.
- **Content_Object**: An S3 object that holds file content, stored once per unique content hash.
- **Manifest**: A JSON document in S3 that maps original relative paths to Content_Object hashes.
- **Uploader**: The component that transfers Content_Objects to S3 using multipart upload.
- **Job**: A persisted unit of background work with a state, progress, and checkpoint.
- **Job_Runner**: The component that claims and executes Jobs.
- **Scheduler**: The component that enqueues Jobs from cron expressions.
- **Watcher**: The component that enqueues Jobs from filesystem change events.
- **Bucket_Setup**: The component that applies and checks S3 versioning and lifecycle configuration.
- **Notifier**: The component that sends alerts through the configured providers.
- **Restore_Service**: The component that downloads and decrypts Content_Objects.
- **Master_Key**: The user-held key used to wrap per-file keys for client-side encryption.
- **Safety_Stop**: A Job outcome in which the Backup_Manager halts before any delete because a safety condition failed.
- **Grace_Period**: The configurable delay between a Content_Object becoming unreferenced and its removal from S3.

## Requirements

### Requirement 1: Disk and Mount Discovery

**User Story:** As a user, I want to see all disks and mounts on this machine, so that I can choose what to analyze and back up.

#### Acceptance Criteria

1. WHEN the user opens the Volumes page, THE Volume_Provider SHALL list each Volume with its label, mount path, total bytes, and free bytes.
2. WHERE the operating system is Linux, THE Volume_Provider SHALL exclude pseudo filesystems from the Volume list.
3. THE Volume_Provider SHALL identify each Volume by its volume serial or filesystem UUID.
4. WHEN a Volume reappears under a different drive letter or mount path, THE Backup_Manager SHALL associate it with its existing Backup_Rules by its identifier.
5. WHEN the Volume_Provider detects a USB-attached disk, THE Volume_Provider SHALL flag the Volume as an External_Volume.
6. WHEN the user marks a Volume as external, THE Backup_Manager SHALL flag the Volume as an External_Volume.
7. WHEN a Volume is connected or disconnected, THE Dashboard SHALL update the Volume list without a page reload.

### Requirement 2: Filesystem Scanning and Indexing

**User Story:** As a user, I want folders scanned and indexed, so that I can see what is stored and what changed.

#### Acceptance Criteria

1. WHEN a scan Job runs, THE Scanner SHALL record the path, size, and modification time of each file under the scan roots.
2. WHEN a file matches an exclude pattern, THE Scanner SHALL skip the file.
3. THE Scanner SHALL NOT follow symbolic links or junctions unless the Backup_Rule enables it.
4. WHEN a file's size and modification time match its existing File_Entry, THE Scanner SHALL keep the stored hashes without re-reading the file.
5. IF the Scanner cannot read a file, THEN THE Scanner SHALL record a warning for that file and continue scanning.
6. WHEN a previously indexed file no longer exists, THE Scanner SHALL mark its File_Entry as deleted.
7. WHEN a scan Job is resumed after interruption, THE Scanner SHALL continue from its last completed directory.

### Requirement 3: Duplicate Detection

**User Story:** As a user, I want duplicate files identified, so that I can reduce wasted space and avoid uploading the same content twice.

#### Acceptance Criteria

1. WHEN the user starts duplicate analysis, THE Duplicate_Analyzer SHALL group File_Entries by file size.
2. THE Duplicate_Analyzer SHALL compute a full SHA-256 hash only for files that share both size and first-and-last 64 KB hashes with another file.
3. THE Duplicate_Analyzer SHALL place File_Entries with equal SHA-256 hashes into the same Duplicate_Set.
4. THE Duplicate_Analyzer SHALL NOT place File_Entries with different SHA-256 hashes into the same Duplicate_Set.
5. WHEN analysis completes, THE Dashboard SHALL display each Duplicate_Set with its file paths and the reclaimable bytes.
6. THE Duplicate_Analyzer SHALL NOT delete or modify any local file.

### Requirement 4: Backup Rule Management

**User Story:** As a user, I want to define which folders are backed up and how, so that I can control what goes to external storage.

#### Acceptance Criteria

1. WHEN the user submits a valid Backup_Rule, THE Backup_Manager SHALL persist the Backup_Rule.
2. IF a Backup_Rule contains an invalid cron expression, THEN THE Backup_Manager SHALL reject it and report the invalid field.
3. IF a Backup_Rule root is outside every known Volume, THEN THE Backup_Manager SHALL reject the Backup_Rule.
4. WHEN the user requests a dry run for a Backup_Rule, THE Sync_Planner SHALL return the Sync_Plan without uploading or deleting any object.
5. WHEN the user deletes a Backup_Rule, THE Backup_Manager SHALL stop its schedule and watchers and SHALL NOT delete any S3 object.

### Requirement 5: Sync Planning and Deduplicated Storage

**User Story:** As a user, I want each unique file content uploaded once, so that duplicates do not waste storage.

#### Acceptance Criteria

1. WHEN a File_Entry's SHA-256 hash has no Content_Object in S3, THE Sync_Planner SHALL plan an upload for that hash.
2. WHEN a File_Entry's SHA-256 hash already has a Content_Object in S3, THE Sync_Planner SHALL plan a Manifest update only.
3. WHEN two or more File_Entries share one SHA-256 hash, THE Sync_Planner SHALL plan at most one upload for that hash.
4. WHEN a Backup_Rule run completes, THE Backup_Manager SHALL write a Manifest that maps every non-deleted File_Entry in the Backup_Rule to its Content_Object hash.
5. WHEN a Content_Object is referenced by no Manifest entry, THE Sync_Planner SHALL mark it with a deletion time equal to the current time plus the Grace_Period.
6. WHEN a marked Content_Object becomes referenced again before its deletion time, THE Sync_Planner SHALL clear the deletion mark.
7. WHEN the Grace_Period of a marked Content_Object elapses, THE Uploader SHALL delete the Content_Object from S3.
8. IF a Backup_Rule root is missing or unreadable, THEN THE Backup_Manager SHALL stop the Job with a Safety_Stop and plan no deletes.
9. IF a Sync_Plan would delete more than the configured percentage of Content_Objects, THEN THE Backup_Manager SHALL stop the Job with a Safety_Stop until the user confirms in the Dashboard.

### Requirement 6: Resumable S3 Upload

**User Story:** As a user, I want uploads to resume after interruptions, so that large transfers do not restart from zero.

#### Acceptance Criteria

1. THE Uploader SHALL upload each new Content_Object with storage class STANDARD.
2. WHEN a file exceeds the multipart threshold, THE Uploader SHALL use multipart upload.
3. WHEN a part upload completes, THE Uploader SHALL persist the upload ID and the completed part list.
4. WHEN a Job is resumed after a restart, THE Uploader SHALL continue the multipart upload from the last persisted completed part.
5. WHEN a part upload fails with a transient error, THE Uploader SHALL retry with exponential backoff up to the configured retry limit.
6. IF an upload checksum does not match, THEN THE Uploader SHALL re-upload the affected part.
7. IF a Job is cancelled, THEN THE Uploader SHALL abort its open multipart uploads.
8. WHERE a bandwidth limit is configured, THE Uploader SHALL keep its transfer rate at or below the limit.
9. IF AWS credentials are invalid or expired, THEN THE Backup_Manager SHALL fail the Job without retrying and report the credential error.

### Requirement 7: Bucket Versioning and Lifecycle

**User Story:** As a user, I want new data in Standard, older data in Infrequent Access, and a few old versions kept, so that storage cost stays low and recent history is recoverable.

#### Acceptance Criteria

1. WHEN the user applies the bucket configuration, THE Bucket_Setup SHALL enable versioning on the bucket.
2. WHEN the user applies the bucket configuration, THE Bucket_Setup SHALL add a lifecycle rule that transitions objects from STANDARD to STANDARD_IA after 30 days.
3. WHEN the user applies the bucket configuration, THE Bucket_Setup SHALL add a lifecycle rule that retains the 3 newest noncurrent versions and expires older noncurrent versions.
4. WHEN the user applies the bucket configuration, THE Bucket_Setup SHALL add a lifecycle rule that aborts incomplete multipart uploads after 7 days.
5. WHEN the user applies the bucket configuration, THE Bucket_Setup SHALL enable the setting that blocks all public access.
6. WHEN the user opens the Bucket page, THE Dashboard SHALL show whether each setting matches the expected configuration.
7. IF the bucket configuration differs from the expected configuration, THEN THE Dashboard SHALL show each differing setting.

### Requirement 8: Encryption and Restore

**User Story:** As a user, I want my backups encrypted and restorable, so that data is protected and I can recover it myself.

#### Acceptance Criteria

1. THE Uploader SHALL request SSE-S3 encryption for every Content_Object that is not client-side encrypted.
2. WHERE a Backup_Rule enables client-side encryption, THE Uploader SHALL encrypt each file with AES-256-GCM using a random per-file key before upload.
3. WHERE a Backup_Rule enables client-side encryption, THE Backup_Manager SHALL wrap each per-file key with the Master_Key and store the wrapped key in the object header.
4. WHERE a Backup_Rule enables client-side encryption, THE Backup_Manager SHALL name each Content_Object using a keyed hash of the file content.
5. WHEN the user enables client-side encryption for the first time, THE Backup_Manager SHALL generate the Master_Key and display it for offline storage.
6. THE Backup_Manager SHALL store the Master_Key in a form protected by the operating system.
7. WHEN the user requests a restore of an encrypted Content_Object, THE Restore_Service SHALL return plaintext identical to the original file content.
8. IF the supplied Master_Key does not unwrap the file key, THEN THE Restore_Service SHALL fail the restore and report a key error without writing partial output.
9. THE Backup_Manager SHALL provide a command-line restore command that performs the same decryption as the Restore_Service.

### Requirement 9: Job Management and Persistence

**User Story:** As a user, I want background tasks to survive restarts and be controllable, so that long backups are reliable.

#### Acceptance Criteria

1. WHEN a Job is created, THE Job_Runner SHALL persist it with state Queued.
2. WHEN a worker claims a Job, THE Job_Runner SHALL set its state to Running.
3. WHILE a Job is Running, THE Job_Runner SHALL persist its checkpoint and progress at least once per processed item.
4. WHEN the Backup_Manager starts and finds a Job in state Running, THE Job_Runner SHALL set its state to Queued and resume it from its checkpoint.
5. WHEN the user pauses a Running Job, THE Job_Runner SHALL set its state to Paused after the current item finishes.
6. WHEN the user resumes a Paused Job, THE Job_Runner SHALL set its state to Queued.
7. WHEN the user cancels a Job, THE Job_Runner SHALL set its state to Cancelled and stop further processing of that Job.
8. WHEN a Job fails after its retry limit, THE Job_Runner SHALL set its state to Failed and record the error.
9. WHEN the user retries a Failed Job, THE Job_Runner SHALL set its state to Queued.
10. THE Job_Runner SHALL limit concurrent running Jobs to the configured concurrency limit.

### Requirement 10: Scheduling and Triggers

**User Story:** As a user, I want backups to run on a schedule, on demand, or when files change, so that I can pick the method that fits each folder.

#### Acceptance Criteria

1. WHEN a Backup_Rule's cron time is reached, THE Scheduler SHALL enqueue a backup Job for the Backup_Rule.
2. WHEN the user requests a manual run, THE Backup_Manager SHALL enqueue a backup Job for the Backup_Rule.
3. WHERE a Backup_Rule enables the Watcher, WHEN a filesystem change occurs under its roots, THE Watcher SHALL enqueue one coalesced incremental Job after a debounce interval.
4. WHERE a Backup_Rule enables catch-up, WHEN the Backup_Manager starts after a missed scheduled time, THE Scheduler SHALL enqueue one backup Job for the Backup_Rule.
5. WHILE a backup Job for a Backup_Rule is Queued or Running, THE Backup_Manager SHALL NOT enqueue a second backup Job for the same Backup_Rule.
6. THE Backup_Manager SHALL run a periodic reconciliation scan for each Backup_Rule that enables the Watcher.

### Requirement 11: Dashboard Monitoring

**User Story:** As a user, I want to monitor background work in the dashboard, so that I know what the app is doing.

#### Acceptance Criteria

1. WHEN a Job's state or progress changes, THE Dashboard SHALL display the change without a page reload.
2. WHILE a Job is Running, THE Dashboard SHALL display bytes transferred, files processed, current file, transfer rate, and estimated time remaining.
3. WHEN the user opens a Job, THE Dashboard SHALL display its log entries and file-level errors.
4. THE Dashboard SHALL display the last backup result and the next scheduled run for each Backup_Rule.
5. THE Dashboard SHALL provide pause, resume, cancel, and retry actions for Jobs in states that allow them.
6. WHEN the Dashboard reconnects after a lost connection, THE Dashboard SHALL refresh its displayed state from the Backup_Manager.

### Requirement 12: Alerts

**User Story:** As a user, I want to be alerted when something goes wrong, so that I do not discover failures late.

#### Acceptance Criteria

1. WHERE the Telegram provider is configured, THE Notifier SHALL send alerts through the Telegram provider.
2. WHERE the SNS provider is configured, THE Notifier SHALL send alerts through the SNS provider.
3. WHEN a Job enters state Failed, THE Notifier SHALL send an alert that names the Backup_Rule and the error.
4. WHEN a Job ends in a Safety_Stop, THE Notifier SHALL send an alert that names the Backup_Rule and the safety condition.
5. WHERE success alerts are enabled, WHEN a backup Job succeeds, THE Notifier SHALL send a summary alert.
6. WHEN the user requests a test notification, THE Notifier SHALL send a test message through each configured provider.
7. IF a notification provider fails to deliver an alert, THEN THE Notifier SHALL log the failure and SHALL NOT change the state of the Job.
8. WHILE identical alerts repeat within the throttle interval, THE Notifier SHALL send only the first alert.

### Requirement 13: Access Control and Secrets

**User Story:** As a user, I want the app to be safe on my machine, so that only I can control it and my credentials stay private.

#### Acceptance Criteria

1. THE Backup_Manager SHALL listen on the loopback address by default.
2. WHERE LAN access is enabled, THE Backup_Manager SHALL require TLS.
3. THE Backup_Manager SHALL require authentication for every API endpoint except login.
4. IF five consecutive login attempts fail, THEN THE Backup_Manager SHALL reject further login attempts for a lockout interval.
5. THE Backup_Manager SHALL store the user password as a salted hash.
6. THE Backup_Manager SHALL protect stored secrets with the operating system or the ASP.NET Core Data Protection facility.
7. THE Backup_Manager SHALL NOT write secrets to logs.
8. IF a requested path is outside every known Volume and Backup_Rule root, THEN THE Backup_Manager SHALL reject the request.
9. THE Backup_Manager SHALL read AWS credentials from a named profile or environment variables.

### Requirement 14: Cross-Platform Operation

**User Story:** As a user, I want the same app to run on Windows and Linux, so that I can use it on both of my machines.

#### Acceptance Criteria

1. WHERE the operating system is Windows, THE Backup_Manager SHALL run as a Windows Service.
2. WHERE the operating system is Linux, THE Backup_Manager SHALL run under systemd.
3. THE Backup_Manager SHALL select the Volume_Provider implementation for the current operating system at startup.
4. THE Backup_Manager SHALL store relative paths in the Manifest using forward slashes on every operating system.
5. WHEN the Backup_Manager completes a successful backup Job, THE Backup_Manager SHALL upload a copy of its SQLite database to the bucket.
