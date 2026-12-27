# Design Document

## Overview

Scans are slow on folders that hold Git repositories because the Scanner lists and hashes every file under `.git` and under folders such as `node_modules` and `bin`. The Watcher also fires on every event in those folders.

The design adds two per-rule settings, `SkipVcs` and `RespectIgnoreFiles`, both true by default. When enabled, the Scanner prunes VCS folders and applies gitignore-style rules from `.gitignore`, `.ignore`, and `.dockerignore` files while it walks. Pruning happens before a directory is listed, so ignored subtrees cost nothing. The Watcher uses the same decision code to drop events from skipped paths.

Key decisions:

- **Prune during the walk.** The Scanner already builds a per-directory child list and applies `GlobMatcher` excludes there. Ignore decisions fit in the same loop. The Backup_Rule's own excludes keep working unchanged.
- **Own gitignore parser, no new package.** The syntax needed is small (`*`, `**`, `?`, `!`, leading and trailing `/`, comments). A small `IgnoreRuleSet` class is easy to test against a reference model.
- **One shared decision class.** `SkipFilter` holds the VCS check and the ignore stack. The Scanner and the Watcher both call it, so they cannot disagree.
- **Defaults on, including existing rules.** The user chose "on by default for every rule". The migration sets both columns to true for existing rows.
- **Known interaction with backups.** Files that become skipped are marked deleted by the next scan, which the Sync_Planner treats as removals. Bucket versioning keeps old versions, and the existing mass-delete safety stop will pause the first backup after upgrade if many files drop out. The user confirms that stop as usual. Nothing else changes in the planner.

## Architecture

```mermaid
flowchart TD
    UI[Dashboard RulesPage] -->|SkipVcs, RespectIgnoreFiles| API[RuleEndpoints]
    API --> SVC[BackupRuleService]
    SVC --> DB[(BackupRule columns)]
    JOB[BackupJobHandler] -->|ScanRequest with settings| SCAN[FileScanner]
    SCAN --> SF[SkipFilter]
    WATCH[Watcher] -->|event path| SF
    SF --> IRS[IgnoreRuleSet per ignore file]
    SCAN --> FS[IScanFileSystem]
    WATCH --> FS
```

Walk order stays as it is today. For each directory the Scanner lists children, reads any Ignore_Files among them, builds a child `SkipFilter` scope, and filters children with it. Only surviving directories are visited.

## Components and Interfaces

### `IgnoreRuleSet` (new, `Scanning/IgnoreRuleSet.cs`)

Parses the text of one Ignore_File.

```csharp
public sealed class IgnoreRuleSet
{
    public static IgnoreRuleSet Parse(string text, bool ignoreCase);

    /// <summary>
    /// Verdict for a path relative to the directory that holds the file (forward slashes).
    /// Null when no rule matches. True = ignored, false = re-included by a '!' rule.
    /// The last matching rule wins.
    /// </summary>
    public bool? Evaluate(string relativePath, bool isDirectory);
}
```

Parsing rules: trim trailing spaces, skip blank lines and lines starting with `#`, a leading `!` negates, a trailing `/` makes the rule directory-only, a leading `/` or any inner `/` anchors the rule to the file's directory, a rule without `/` matches the final name at any depth. Glob translation reuses the `*`, `**`, `?` behavior of `GlobMatcher`.

### `SkipFilter` (new, `Scanning/SkipFilter.cs`)

Immutable scope chain. Each directory gets a child scope that adds that directory's ignore files.

```csharp
public sealed class SkipFilter
{
    public static readonly string[] VcsFolderNames = [".git", ".hg", ".svn"];
    public static readonly string[] IgnoreFileNames = [".dockerignore", ".ignore", ".gitignore"];

    public static SkipFilter Root(bool skipVcs, bool respectIgnore, bool ignoreCase);

    /// <summary>Child scope for a directory, with the rule sets read from its ignore files.</summary>
    public SkipFilter Enter(string relDir, IReadOnlyList<IgnoreRuleSet> ruleSets);

    /// <summary>True when the child must be skipped.</summary>
    public bool IsSkipped(string relPath, bool isDirectory);
}
```

Decision order for a child:

1. If `skipVcs` and the child is a directory named in `VcsFolderNames`, skip.
2. If `respectIgnore`, walk scopes from deepest to shallowest. In each scope, evaluate its rule sets in the order `.dockerignore`, `.ignore`, `.gitignore`, so the later file wins on a conflict. The first scope that returns a non-null verdict decides. A true verdict skips the child.

Because the Scanner never enters a skipped directory, a `!` rule below an ignored directory has no effect (2.13).

### `FileScanner` changes

- `ScanRequest` gains `SkipVcs` and `RespectIgnoreFiles` (both default true).
- `Run` keeps the `GlobMatcher` check, then calls `SkipFilter.IsSkipped`. `WalkAsync` receives the current `SkipFilter`, reads the ignore files among the listed children through `IScanFileSystem.OpenRead`, and passes `filter.Enter(relDir, ruleSets)` to child directories. Each ignore file is read once per scan because each directory is walked once. On resume, the existing logic still walks every ancestor of the checkpoint directory, so their ignore files are read and every directory after the checkpoint receives the same scope chain as in an uninterrupted scan.
- An unreadable ignore file adds a `ScanWarning` and an empty rule set (3.3).
- `MarkDeletedNotScannedSinceAsync` already marks every entry not touched during the scan as deleted, so newly skipped files are removed from the index without extra code (4.1).

### `IScanFileSystem`

No interface change. Ignore files are read with `OpenRead`, which lets tests count reads.

### `Watcher` changes

`IRootWatcher` callbacks change from `Action` to `Action<string>` and pass the full event path (for `Renamed`, the new path; for `Error`, an empty string, which always notifies). `Watcher` builds a `PathSkipEvaluator` for each rule. The evaluator takes an event path, makes it relative to the matching root, walks ancestor directories from the root downward, reads their ignore files with a small cache keyed by file path and modification time, and calls `SkipFilter`. Rules:

- A path inside a VCS_Folder is dropped when `SkipVcs` is on.
- An ignored path is dropped when `RespectIgnoreFiles` is on.
- A change to an Ignore_File notifies unless that file is itself skipped (5.3).
- An empty path always notifies.

### Rule persistence and API

- `BackupRule` gains `bool SkipVcs` and `bool RespectIgnoreFiles`, both defaulting to true.
- A new EF migration adds two `INTEGER NOT NULL DEFAULT 1` columns, so existing rows become true.
- `BackupRuleInput` gains nullable `SkipVcs` and `RespectIgnoreFiles`. On create, null means true. On update, null keeps the stored value.
- `RuleRequest` and `RuleDto` in `RuleEndpoints` carry both fields.
- `BackupJobHandler` copies the two settings from the rule into `ScanRequest`.

### Dashboard

`RulesPage.tsx` gets two `Switch` controls next to the exclude field, labeled "Skip .git and other VCS folders" and "Respect .gitignore, .ignore, and .dockerignore". When the second switch is off, an `Alert` states that ignored files will be backed up. `adminTypes.ts` and `FormState` gain `skipVcs` and `respectIgnoreFiles`, and the submit payload sends both.

## Data Models

```csharp
public class BackupRule
{
    // existing members unchanged
    public bool SkipVcs { get; set; } = true;
    public bool RespectIgnoreFiles { get; set; } = true;
}
```

```typescript
interface Rule { skipVcs: boolean; respectIgnoreFiles: boolean; /* existing fields */ }
interface RuleInput { skipVcs?: boolean; respectIgnoreFiles?: boolean; /* existing fields */ }
```

## Error Handling

| Condition | Behavior |
| --- | --- |
| Ignore file cannot be opened or read | Add a `ScanWarning` with its path, treat it as empty, continue (3.3). |
| Ignore file has invalid UTF-8 or odd lines | Decode with replacement characters. A line that fails glob translation is skipped and counted as a warning. |
| Watcher cannot read an ignore file | Treat it as empty and notify, because an unnecessary Job is safer than a missed one. |
| Many files drop out after upgrade | Existing mass-delete safety stop in the Sync_Planner applies and the user confirms it. |

## Testing Strategy

Property-based tests use FsCheck.Xunit (already in the test project) with at least 100 iterations. Each property test carries the tag `Feature: scan-ignore-rules, Property N: <text>`.

- **Property tests:** scanner against a reference model, matcher last-match-wins, comment insensitivity, rescan marks newly skipped files deleted, resume equivalence, and watcher filter agreement with the scanner.
- **Example tests:** trailing and leading slash rules (2.7, 2.8), settings off (1.3, 2.10), defaults (1.4, 2.11), `.gitignore` itself indexed (3.2), no re-include below ignored directory (2.13), one read per ignore file (2.12), ignore-file change notifies (5.3), API omit semantics (6.4), EF round trip (6.1).
- **Edge case test:** unreadable ignore file warns (3.3), using the existing fault-injecting fake `IScanFileSystem`.
- **Integration tests:** migration sets true on existing rows (6.2) and the rules API returns both settings (6.3), using the existing `WebApplicationFactory` setup.
- **Dashboard component tests (Vitest):** toggles render, payload carries both values, warning note shows (6.5, 6.6, 6.7).

Requirement coverage: 1.1 and 1.2 by Property 1. 2.1 to 2.4 and 3.1 by Property 1. 2.5 and 2.6 by Property 2. 2.9 by Property 3. 4.1 by Property 4. 4.2 by Property 5. 5.1 and 5.2 by Property 6. All other criteria by the example, edge, integration, and component tests above.

## Correctness Properties

*A property is a statement that must hold for every valid input. Each property below is implemented by one property-based test.*

### Property 1: Scanner indexes exactly the reference-model set

*For any* generated directory tree, any generated Ignore_Files at any depth, any exclude patterns, and any combination of the two settings, the set of paths the Scanner indexes SHALL equal the files that a reference model keeps, where the model removes a path if an exclude pattern matches it, or if SkipVcs is on and an ancestor is a VCS_Folder, or if RespectIgnoreFiles is on and the deepest applicable verdict ignores it or one of its ancestors. In addition, the Scanner SHALL NOT call `ListDirectory` on any skipped directory.

**Validates: Requirements 1.1, 1.2, 2.1, 2.2, 2.3, 2.4, 3.1**

### Property 2: Last matching rule wins

*For any* rule file text and any path, `IgnoreRuleSet.Evaluate` SHALL return the verdict of the last rule in the file that matches the path, or null when none match, where a `!` rule gives a false verdict.

**Validates: Requirements 2.5, 2.6**

### Property 3: Comments and blank lines do not change verdicts

*For any* rule file text and any path, inserting blank lines and `#` comment lines at any positions SHALL NOT change the result of `IgnoreRuleSet.Evaluate`.

**Validates: Requirements 2.9**

### Property 4: Rescan removes newly skipped entries

*For any* generated tree that is scanned with an empty ignore configuration and then rescanned after adding Ignore_Files, every File_Entry whose path the new configuration skips SHALL be marked deleted, and every other File_Entry SHALL stay not deleted.

**Validates: Requirements 4.1**

### Property 5: Resumed scan matches an uninterrupted scan

*For any* generated tree, settings, and checkpoint taken after any directory, scanning with that checkpoint SHALL produce the same final set of non-deleted File_Entries as a scan without a checkpoint.

**Validates: Requirements 4.2**

### Property 6: Watcher filter agrees with the Scanner

*For any* generated tree, settings, and file path in that tree, the `PathSkipEvaluator` SHALL drop the event for the path if and only if the Scanner does not index the path, except that a path that is an Ignore_File and is not otherwise skipped SHALL always notify.

**Validates: Requirements 5.1, 5.2**
