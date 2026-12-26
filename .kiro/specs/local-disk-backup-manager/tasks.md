# Implementation Plan: Local Disk Backup Manager

## Overview

Implementation uses C# on .NET (ASP.NET Core, EF Core with SQLite, AWS SDK for .NET) for the backend and React with Vite (TypeScript) for the Dashboard. Property tests use FsCheck with xUnit, at least 100 iterations each. Tasks build from the data layer and core services up to orchestration, API, and UI. Tasks marked with `*` are optional tests.

## Tasks

- [x] 1. Scaffold the solution
  - [x] 1.1 Create the .NET solution
    - Create projects for the host, core library, tests, and the restore CLI, with xUnit, FsCheck, and Testcontainers references
    - Add Serilog logging and configuration binding for listen address, concurrency limit, and Grace_Period
    - _Requirements: 13.1, 14.3_
  - [x] 1.2 Create the React + Vite TypeScript project
    - Configure the Vite build output to be served as static files by the host
    - Add Vitest and React Testing Library
    - _Requirements: 11.1_

- [x] 2. Build the persistence layer
  - [x] 2.1 Implement the EF Core model and migrations
    - Add `Volume`, `FileEntry`, `BackupRule`, `BackupRuleRoot`, `ContentObject`, `UploadSession`, `Job`, `JobItem`, `JobEvent`, and `Setting` entities
    - Enable SQLite WAL mode and a single-writer pattern with short transactions
    - _Requirements: 2.1, 4.1, 5.5, 6.3, 9.1_
  - [x] 2.2 Implement the settings and secrets store
    - Protect secret settings with ASP.NET Core Data Protection and DPAPI or a `0600` key file
    - _Requirements: 13.6, 8.6_

- [x] 3. Implement security
  - [x] 3.1 Implement authentication
    - Add password setup and login endpoints with salted Argon2id or PBKDF2 hashing, cookie sessions, anti-forgery protection, and a five-failure lockout
    - Require authentication on every endpoint except login
    - _Requirements: 13.3, 13.4, 13.5_
  - [x] 3.2 Write property test for password hashing
    - **Property 25: Password hashing**
    - **Validates: Requirements 13.5**
  - [x] 3.3 Implement path confinement and network binding
    - Normalize and confine requested paths to known Volumes and rule roots
    - Bind to loopback by default and require TLS when LAN access is enabled
    - _Requirements: 13.1, 13.2, 13.8_
  - [x] 3.4 Write property test for path confinement
    - **Property 27: Path confinement**
    - **Validates: Requirements 13.8**
  - [x] 3.5 Implement log redaction for secrets
    - Add a Serilog destructuring and message filter that masks known secret values
    - _Requirements: 13.7_
  - [x] 3.6 Write property test for secrets in logs
    - **Property 26: Secrets never appear in logs**
    - **Validates: Requirements 13.7**

- [x] 4. Implement disk and mount discovery
  - [x] 4.1 Implement `IVolumeProvider` for Linux and Windows
    - Linux: parse `/proc/self/mountinfo` and `/sys/block/*/removable`, excluding pseudo filesystems
    - Windows: use `DriveInfo` and WMI `Win32_DiskDrive` to flag USB disks
    - Select the implementation at startup and support the manual external flag
    - _Requirements: 1.1, 1.2, 1.5, 1.6, 14.3_
  - [x] 4.2 Write property test for pseudo filesystem exclusion
    - **Property 1: Pseudo filesystems are never listed**
    - **Validates: Requirements 1.2**
  - [x] 4.3 Implement volume identity and rule resolution
    - Track Volumes by serial or UUID and resolve Backup_Rule roots against the current mount path
    - _Requirements: 1.3, 1.4_
  - [x] 4.4 Write property test for rule resolution by identifier
    - **Property 2: Rules follow the volume identifier**
    - **Validates: Requirements 1.3, 1.4**

- [x] 5. Implement the scanner
  - [x] 5.1 Implement directory scanning and the file index
    - Record size and modification time, apply exclude globs, skip symlinks and junctions by default, keep hashes for unchanged files, mark removed files deleted
    - Record per-file warnings for unreadable files and checkpoint the last completed directory
    - _Requirements: 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7_
  - [x] 5.2 Write property test for index correctness
    - **Property 3: Scan index matches the filesystem**
    - **Validates: Requirements 2.1, 2.2, 2.6**
  - [x] 5.3 Write property test for hash reuse
    - **Property 4: Unchanged files are not re-hashed**
    - **Validates: Requirements 2.4**
  - [x] 5.4 Write property test for scan resume
    - **Property 5: Interrupted scans equal uninterrupted scans**
    - **Validates: Requirements 2.7**

- [x] 6. Implement duplicate detection
  - [x] 6.1 Implement the staged duplicate analyzer
    - Group by size, then first-and-last 64 KB hash, then full SHA-256, and compute reclaimable bytes
    - Make the analyzer read-only with respect to local files
    - _Requirements: 3.1, 3.2, 3.3, 3.4, 3.5, 3.6_
  - [x] 6.2 Write property test for duplicate sets
    - **Property 6: Duplicate sets equal content groups**
    - **Validates: Requirements 3.2, 3.3, 3.4**
  - [x] 6.3 Write property test for reclaimable bytes
    - **Property 7: Reclaimable bytes formula**
    - **Validates: Requirements 3.5**
  - [x] 6.4 Write property test for read-only analysis
    - **Property 8: Duplicate analysis does not change local files**
    - **Validates: Requirements 3.6**

- [x] 7. Implement the job engine
  - [x] 7.1 Implement the persistent job queue, state machine, and runner
    - Implement states Queued, Running, Paused, Succeeded, Failed, Cancelled and the allowed transitions
    - Add the concurrency limit, per-item checkpoint writes, and requeue of Running Jobs at startup
    - _Requirements: 9.1, 9.2, 9.3, 9.4, 9.5, 9.6, 9.7, 9.8, 9.9, 9.10_
  - [x] 7.2 Write property test for the Job state machine
    - **Property 20: Job state machine**
    - **Validates: Requirements 9.1, 9.2, 9.4, 9.5, 9.6, 9.7, 9.8, 9.9**
  - [x] 7.3 Write property test for the concurrency limit
    - **Property 21: Concurrency limit**
    - **Validates: Requirements 9.10**
  - [x] 7.4 Implement the job event and progress publisher
    - Publish state changes, progress (bytes, files, current file, rate, ETA), and log entries to an in-process channel and persist `JobEvent` rows
    - _Requirements: 11.2, 11.3_

- [x] 8. Checkpoint: foundation complete
  - Ensure all tests pass, ask the user if questions arise.

- [x] 9. Implement rules and triggers
  - [x] 9.1 Implement Backup_Rule validation and persistence
    - Validate cron expressions with Cronos and reject roots outside known Volumes
    - Keep S3 objects when a rule is deleted
    - _Requirements: 4.1, 4.2, 4.3, 4.5_
  - [x] 9.2 Write property test for rule round trip and cron validation
    - **Property 9: Backup rule round trip and validation**
    - **Validates: Requirements 4.1, 4.2**
  - [x] 9.3 Implement the Scheduler, manual run, and catch-up
    - Enqueue Jobs from cron times and manual requests, and enqueue one Job at startup for missed runs when catch-up is enabled
    - Refuse to enqueue a second Job while one is Queued or Running for the same rule
    - _Requirements: 10.1, 10.2, 10.4, 10.5_
  - [x] 9.4 Implement the Watcher and reconciliation scan
    - Debounce and coalesce `FileSystemWatcher` events into one incremental Job, and schedule a periodic reconciliation scan
    - _Requirements: 10.3, 10.6_
  - [x] 9.5 Write property test for watcher coalescing
    - **Property 22: Watcher coalescing**
    - **Validates: Requirements 10.3**
  - [x] 9.6 Write property test for one active Job per rule
    - **Property 23: One active backup Job per rule**
    - **Validates: Requirements 10.5**

- [x] 10. Implement planning and the manifest
  - [x] 10.1 Implement the Manifest model and serializer
    - Store relative paths with forward slashes and map each path to its content hash
    - _Requirements: 5.4, 14.4_
  - [x] 10.2 Implement the Sync_Planner
    - Plan uploads once per missing hash, Manifest-only updates for existing hashes, deletion marking with Grace_Period, mark clearing, and delete execution after the Grace_Period
    - Add Safety_Stops for missing roots and for deletes above the configured percentage
    - _Requirements: 5.1, 5.2, 5.3, 5.5, 5.6, 5.7, 5.8, 5.9_
  - [x] 10.3 Implement dry-run planning
    - Return the Sync_Plan without calling any S3 write operation
    - _Requirements: 4.4_
  - [x] 10.4 Write property test for upload planning
    - **Property 11: Planner uploads each missing hash exactly once**
    - **Validates: Requirements 5.1, 5.2, 5.3**
  - [x] 10.5 Write property test for the Manifest
    - **Property 12: Manifest completeness and path normalization**
    - **Validates: Requirements 5.4, 14.4**
  - [x] 10.6 Write property test for deletion marking
    - **Property 13: Deletion marking follows references**
    - **Validates: Requirements 5.5, 5.6, 5.7**
  - [x] 10.7 Write property test for the mass-delete threshold
    - **Property 14: Mass-delete threshold stops the plan**
    - **Validates: Requirements 5.9**
  - [x] 10.8 Write property test for dry run
    - **Property 10: Dry run has no side effects**
    - **Validates: Requirements 4.4**

- [x] 11. Implement S3 upload and bucket setup
  - [x] 11.1 Implement the resumable S3 uploader
    - Use multipart upload above the threshold, `STANDARD` storage class, SSE-S3 headers, and SHA-256 checksums
    - Persist upload ID and completed parts, retry with backoff and jitter, abort on cancel, honor a bandwidth limit, and fail fast on credential errors
    - _Requirements: 6.1, 6.2, 6.3, 6.4, 6.5, 6.6, 6.7, 6.8, 6.9, 8.1_
  - [x] 11.2 Write property test for retry backoff
    - **Property 15: Retry backoff is bounded**
    - **Validates: Requirements 6.5**
  - [x] 11.3 Implement Bucket_Setup and configuration diff
    - Apply versioning, the 30-day `STANDARD_IA` transition, retention of 3 noncurrent versions, the 7-day multipart abort, and public access block
    - Compare the live configuration with the expected one and return the differing settings
    - _Requirements: 7.1, 7.2, 7.3, 7.4, 7.5, 7.6, 7.7_
  - [x] 11.4 Write property test for the configuration diff
    - **Property 16: Lifecycle configuration diff**
    - **Validates: Requirements 7.6, 7.7**
  - [x] 11.5 Write S3 integration tests with MinIO or LocalStack
    - Cover storage class, multipart resume after process kill, checksum mismatch, cancel abort, versioning, and lifecycle application
    - _Requirements: 6.1, 6.2, 6.3, 6.4, 6.6, 6.7, 7.1, 7.2, 7.3, 7.4, 7.5_

- [x] 12. Implement encryption and restore
  - [x] 12.1 Implement client-side encryption and key management
    - Implement chunked AES-256-GCM with a random per-file key wrapped by the Master_Key, header format, HMAC-SHA-256 object naming, and Master_Key generation and display
    - _Requirements: 8.2, 8.3, 8.4, 8.5, 8.6_
  - [x] 12.2 Write property test for the encryption round trip
    - **Property 17: Client-side encryption round trip**
    - **Validates: Requirements 8.2, 8.3, 8.7**
  - [x] 12.3 Write property test for wrong-key failure
    - **Property 18: Wrong key fails without output**
    - **Validates: Requirements 8.8**
  - [x] 12.4 Write property test for keyed object names
    - **Property 19: Keyed object names**
    - **Validates: Requirements 8.4**
  - [x] 12.5 Implement Restore_Service and the CLI restore command
    - Download, unwrap, decrypt, and write output atomically so a key error leaves no partial file
    - _Requirements: 8.7, 8.8, 8.9_

- [x] 13. Implement alerts
  - [x] 13.1 Implement the Notifier with Telegram and SNS providers
    - Send failure, Safety_Stop, optional success, and test alerts, throttle identical alerts, and isolate provider errors from Jobs
    - _Requirements: 12.1, 12.2, 12.3, 12.4, 12.5, 12.6, 12.7, 12.8_
  - [x] 13.2 Write property test for alert throttling
    - **Property 24: Alert throttling**
    - **Validates: Requirements 12.8**

- [x] 14. Orchestrate the backup Job
  - [x] 14.1 Implement the backup Job handler
    - Run scan, plan, upload, Manifest write, staged deletes, alerts, and the SQLite database backup upload after success
    - _Requirements: 5.4, 12.3, 12.4, 12.5, 14.5_

- [x] 15. Implement the API and real-time channel
  - [x] 15.1 Implement REST endpoints
    - Add endpoints for auth, volumes, browse, scans, duplicates, rules, jobs, bucket, restore, settings, and notification test, all behind authentication and path confinement
    - _Requirements: 1.1, 1.6, 3.5, 4.4, 7.6, 8.7, 9.5, 9.6, 9.7, 9.9, 10.2, 11.5, 12.6, 13.3_
  - [x] 15.2 Implement the SignalR hub
    - Emit `JobUpdated`, `JobProgress`, `LogAppended`, and `VolumeChanged` events and a state snapshot on reconnect
    - _Requirements: 1.7, 11.1, 11.2, 11.6_
  - [x] 15.3 Write API tests with `WebApplicationFactory`
    - Cover authentication on every endpoint, lockout, job actions, and SignalR events
    - _Requirements: 13.3, 13.4, 11.1_

- [x] 16. Checkpoint: backend complete
  - Ensure all tests pass, ask the user if questions arise.

- [x] 17. Build the Dashboard
  - [x] 17.1 Build the app shell
    - Add login, routing, API client, and SignalR connection with reconnect and state refresh
    - _Requirements: 11.1, 11.6, 13.3_
  - [x] 17.2 Build the Overview and Jobs pages
    - Show live progress, logs, file-level errors, last result, next run, and pause, resume, cancel, and retry actions
    - _Requirements: 11.2, 11.3, 11.4, 11.5_
  - [x] 17.3 Build the Volumes, Browser, and Duplicates pages
    - Show volumes with free space and the external flag, folder sizes, and duplicate sets with reclaimable bytes
    - _Requirements: 1.1, 1.7, 3.5_
  - [x] 17.4 Build the Rules, Bucket, Restore, and Settings pages
    - Support rule editing with dry-run preview, bucket status and apply, restore with key input, and notification and AWS settings
    - _Requirements: 4.1, 4.4, 7.6, 7.7, 8.7, 12.6_
  - [x] 17.5 Write component tests with Vitest
    - Cover live update rendering, reconnect refresh, and job action availability
    - _Requirements: 11.1, 11.5, 11.6_
  - [x] 17.6 Write Playwright end-to-end tests
    - Cover login, create rule, run Job, and see progress
    - _Requirements: 11.2, 10.2_

- [x] 18. Package and host the application
  - [x] 18.1 Add Windows Service and systemd hosting
    - Use `UseWindowsService` and `UseSystemd`, serve the built SPA, and add install scripts and a sample unit file
    - _Requirements: 14.1, 14.2_
  - [x] 18.2 Add cross-platform CI and smoke tests
    - Run the test suite on Windows and Linux runners and verify service startup
    - _Requirements: 14.1, 14.2, 14.3_

- [x] 19. Final checkpoint
  - Ensure all tests pass, ask the user if questions arise.

## Notes

- Tasks marked `*` are optional tests. Property tests are one-to-one with the properties in the design.
- Checkpoints run the full test suite before work continues.
- Client-side encryption is optional per rule. SSE-S3 is the default.
- The four open questions in the design use their documented defaults. Changing them affects tasks 10, 12, and 14.

## Task Dependency Graph

```json
{
  "waves": [
    { "id": 0, "tasks": ["1.1", "1.2"] },
    { "id": 1, "tasks": ["2.1", "2.2"] },
    { "id": 2, "tasks": ["3.1", "3.3", "3.5", "4.1", "5.1", "7.1", "10.1", "11.1", "11.3", "12.1", "13.1"] },
    { "id": 3, "tasks": ["3.2", "3.4", "3.6", "4.2", "4.3", "5.2", "5.3", "5.4", "6.1", "7.2", "7.3", "7.4", "10.2", "11.2", "11.4", "12.2", "12.3", "12.4", "12.5", "13.2"] },
    { "id": 4, "tasks": ["4.4", "6.2", "6.3", "6.4", "9.1", "10.3", "10.4", "10.5", "10.6", "10.7", "11.5"] },
    { "id": 5, "tasks": ["8", "9.2", "9.3", "9.4", "10.8"] },
    { "id": 6, "tasks": ["9.5", "9.6", "14.1"] },
    { "id": 7, "tasks": ["15.1", "15.2", "18.1"] },
    { "id": 8, "tasks": ["15.3", "17.1", "18.2"] },
    { "id": 9, "tasks": ["16", "17.2", "17.3", "17.4"] },
    { "id": 10, "tasks": ["17.5", "17.6"] },
    { "id": 11, "tasks": ["19"] }
  ]
}
```
