# Requirements Document

## Introduction

Scanning folders that contain Git repositories is slow. The Scanner walks and hashes every file under `.git` and under build or dependency folders that a `.gitignore` already lists. The Watcher also starts a Job for each change inside those folders. This feature makes the Scanner and the Watcher skip VCS folders and paths matched by ignore files by default. Each Backup_Rule can turn either behavior off, because ignored files such as `.env` may still need a backup.

## Glossary

- **Backup_Manager**: The application that scans local volumes and backs them up to S3.
- **Backup_Rule**: A user-defined configuration of source roots, include and exclude patterns, schedule, watcher toggle, encryption mode, and destination prefix.
- **Scanner**: The component that walks scan roots and records File_Entries.
- **Watcher**: The component that watches rule roots and enqueues a Job when files change.
- **File_Entry**: An index row for one file, with path, size, modification time, and hashes.
- **VCS_Folder**: A directory named `.git`, `.hg`, or `.svn`.
- **Ignore_File**: A file named `.gitignore`, `.ignore`, or `.dockerignore`.
- **Ignore_Rule**: One non-comment line in an Ignore_File, using gitignore syntax: `*`, `**`, `?`, a leading `/` to anchor, a trailing `/` for directories only, and a leading `!` to negate.
- **Ignore_Scope**: The directory that holds an Ignore_File and all of its descendants. Ignore_Rules apply only inside their Ignore_Scope.
- **Skip_Vcs_Setting**: The Backup_Rule boolean that makes the Scanner and Watcher skip VCS_Folders. The default is true.
- **Respect_Ignore_Setting**: The Backup_Rule boolean that makes the Scanner and Watcher apply Ignore_Rules. The default is true.
- **Dashboard**: The web UI where users edit Backup_Rules.

## Requirements

### Requirement 1: Skip VCS folders

**User Story:** As a user, I want the Scanner to skip `.git` and other VCS folders, so that scans of code folders finish faster.

#### Acceptance Criteria

1. WHILE a Backup_Rule has Skip_Vcs_Setting enabled, THE Scanner SHALL NOT list the contents of any VCS_Folder under the scan root.
2. WHILE a Backup_Rule has Skip_Vcs_Setting enabled, THE Scanner SHALL NOT create or update a File_Entry for any path inside a VCS_Folder.
3. WHILE a Backup_Rule has Skip_Vcs_Setting disabled, THE Scanner SHALL index files inside VCS_Folders.
4. WHEN a new Backup_Rule is created without a Skip_Vcs_Setting value, THE Backup_Manager SHALL set Skip_Vcs_Setting to true.

### Requirement 2: Honor ignore files

**User Story:** As a user, I want the Scanner to honor `.gitignore` files, so that build output and dependency folders are not scanned or backed up.

#### Acceptance Criteria

1. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Scanner SHALL NOT index a file that an applicable Ignore_Rule matches.
2. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Scanner SHALL NOT list the contents of a directory that an applicable Ignore_Rule matches.
3. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Scanner SHALL apply the Ignore_Rules of an Ignore_File only within its Ignore_Scope.
4. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Scanner SHALL treat a match from a deeper Ignore_File as overriding a match from a shallower Ignore_File.
5. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Scanner SHALL treat the last matching Ignore_Rule within one Ignore_File as the result for that file.
6. WHEN an Ignore_Rule starts with `!` and is the last match for a path, THE Scanner SHALL NOT ignore that path.
7. WHEN an Ignore_Rule ends with `/`, THE Scanner SHALL apply the Ignore_Rule only to directories.
8. WHEN an Ignore_Rule starts with `/`, THE Scanner SHALL match it only against paths relative to the directory of its Ignore_File.
9. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Scanner SHALL ignore blank lines and lines that start with `#` in an Ignore_File.
10. WHILE a Backup_Rule has Respect_Ignore_Setting disabled, THE Scanner SHALL index files regardless of Ignore_Files.
11. WHEN a new Backup_Rule is created without a Respect_Ignore_Setting value, THE Backup_Manager SHALL set Respect_Ignore_Setting to true.
12. THE Scanner SHALL read each Ignore_File at most once per scan.
13. THE Scanner SHALL NOT follow a directory excluded by an Ignore_Rule even when an Ignore_Rule inside it would un-ignore a path.

### Requirement 3: Combine with existing excludes

**User Story:** As a user, I want skip rules to combine with my own excludes, so that existing rules keep working.

#### Acceptance Criteria

1. THE Scanner SHALL skip a path when the Backup_Rule exclude patterns, the VCS_Folder check, or an Ignore_Rule match it.
2. THE Scanner SHALL always index the Ignore_File itself unless another skip condition matches it.
3. IF an Ignore_File cannot be read, THEN THE Scanner SHALL record a warning with its path and continue the scan without that file's Ignore_Rules.

### Requirement 4: Remove newly skipped entries

**User Story:** As a user, I want previously indexed files to leave the backup plan once they are skipped, so that stale entries do not stay in the index.

#### Acceptance Criteria

1. WHEN a scan completes, THE Scanner SHALL mark a File_Entry as deleted when its path is now skipped by the VCS_Folder check or by an Ignore_Rule.
2. WHEN a resumed scan skips a directory because of a checkpoint, THE Scanner SHALL apply the same skip decisions as a scan without a checkpoint.

### Requirement 5: Ignore changes in skipped paths

**User Story:** As a user, I want the Watcher to ignore changes in skipped paths, so that Git activity does not trigger endless backup Jobs.

#### Acceptance Criteria

1. WHILE a Backup_Rule has Skip_Vcs_Setting enabled, THE Watcher SHALL NOT enqueue a Job for a change inside a VCS_Folder.
2. WHILE a Backup_Rule has Respect_Ignore_Setting enabled, THE Watcher SHALL NOT enqueue a Job for a change to a path that an applicable Ignore_Rule matches.
3. WHEN a change affects an Ignore_File, THE Watcher SHALL enqueue a Job.

### Requirement 6: Control behavior per rule

**User Story:** As a user, I want to control both behaviors for each rule, so that I can back up ignored files when I need them.

#### Acceptance Criteria

1. THE Backup_Manager SHALL store Skip_Vcs_Setting and Respect_Ignore_Setting for each Backup_Rule.
2. WHEN the Backup_Manager upgrades its database, THE Backup_Manager SHALL set Skip_Vcs_Setting and Respect_Ignore_Setting to true on every existing Backup_Rule.
3. THE Backup_Manager SHALL return Skip_Vcs_Setting and Respect_Ignore_Setting for each Backup_Rule in the rules API.
4. WHEN a rules API request omits Skip_Vcs_Setting or Respect_Ignore_Setting, THE Backup_Manager SHALL keep the stored value on update and use true on create.
5. THE Dashboard SHALL show one toggle for Skip_Vcs_Setting and one toggle for Respect_Ignore_Setting on the Backup_Rule form.
6. WHEN the user saves the Backup_Rule form, THE Dashboard SHALL send both setting values.
7. WHEN the user turns off Respect_Ignore_Setting, THE Dashboard SHALL show a note that ignored files will be backed up.
