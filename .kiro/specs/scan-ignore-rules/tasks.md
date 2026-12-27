# Implementation Plan: Scan Ignore Rules

## Overview

Add `IgnoreRuleSet` and `SkipFilter`, wire them into the Scanner and Watcher, persist two new rule settings, and expose them in the API and Dashboard. Implementation language is C# (.NET) for the backend and TypeScript for the Dashboard.

## Tasks

- [ ] 1. Build the ignore matching core
  - [ ] 1.1 Implement `IgnoreRuleSet` in `src/BackupManager.Core/Scanning/IgnoreRuleSet.cs`
    - Parse comments, blank lines, `!` negation, leading and trailing `/`, `*`, `**`, `?`
    - Expose `Evaluate(relativePath, isDirectory)` returning `bool?` with last-match-wins
    - _Requirements: 2.5, 2.6, 2.7, 2.8, 2.9_
  - [ ]* 1.2 Write property test for last matching rule wins
    - **Property 2: Last matching rule wins**
    - **Validates: Requirements 2.5, 2.6**
  - [ ]* 1.3 Write property test for comments and blank lines
    - **Property 3: Comments and blank lines do not change verdicts**
    - **Validates: Requirements 2.9**
  - [ ] 1.4 Write example tests for trailing slash and leading slash rules
    - _Requirements: 2.7, 2.8_
  - [ ] 1.5 Implement `SkipFilter` in `src/BackupManager.Core/Scanning/SkipFilter.cs`
    - VCS folder check, scope chain with `Enter`, deepest-scope-first evaluation, file order `.dockerignore`, `.ignore`, `.gitignore`
    - _Requirements: 1.1, 2.3, 2.4, 3.1_

- [ ] 2. Integrate the filter into the Scanner
  - [ ] 2.1 Add `SkipVcs` and `RespectIgnoreFiles` to `ScanRequest` and use `SkipFilter` in `FileScanner.WalkAsync`
    - Read ignore files once per directory through `IScanFileSystem.OpenRead`
    - Warn and use an empty rule set when an ignore file cannot be read
    - Keep existing `GlobMatcher` excludes working
    - _Requirements: 1.1, 1.2, 1.3, 2.1, 2.2, 2.10, 2.12, 3.1, 3.2, 3.3_
  - [ ]* 2.2 Write property test for Scanner against the reference model
    - **Property 1: Scanner indexes exactly the reference-model set**
    - **Validates: Requirements 1.1, 1.2, 2.1, 2.2, 2.3, 2.4, 3.1**
  - [ ]* 2.3 Write property test for rescan removing newly skipped entries
    - **Property 4: Rescan removes newly skipped entries**
    - **Validates: Requirements 4.1**
  - [ ]* 2.4 Write property test for resume equivalence
    - **Property 5: Resumed scan matches an uninterrupted scan**
    - **Validates: Requirements 4.2**
  - [ ] 2.5 Write example and edge tests for the Scanner
    - Settings off, `.gitignore` itself indexed, no re-include below an ignored directory, one read per ignore file, unreadable ignore file warns
    - _Requirements: 1.3, 2.10, 2.12, 2.13, 3.2, 3.3_

- [ ] 3. Checkpoint - Scanner tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 4. Persist and expose the settings
  - [ ] 4.1 Add `SkipVcs` and `RespectIgnoreFiles` to `BackupRule`, `BackupRuleInput`, and `BackupRuleService`
    - Null on create means true, null on update keeps the stored value
    - _Requirements: 1.4, 2.11, 6.1, 6.4_
  - [ ] 4.2 Add an EF migration with two `NOT NULL DEFAULT 1` columns and update the model snapshot
    - _Requirements: 6.2_
  - [ ] 4.3 Add both fields to `RuleRequest`, `RuleDto`, and `BackupJobHandler`'s `ScanRequest`
    - _Requirements: 6.3, 1.1, 2.1_
  - [ ] 4.4 Write tests for defaults, EF round trip, API omit semantics, migration default, and API response
    - _Requirements: 1.4, 2.11, 6.1, 6.2, 6.3, 6.4_

- [ ] 5. Make the Watcher skip ignored paths
  - [ ] 5.1 Change `IRootWatcher` and `FileSystemRootWatcherFactory` to pass the event path
    - Empty path for buffer errors
    - _Requirements: 5.1, 5.2_
  - [ ] 5.2 Implement `PathSkipEvaluator` with an ignore-file cache and use it in `Watcher`
    - Always notify for an Ignore_File change that is not itself skipped
    - _Requirements: 5.1, 5.2, 5.3_
  - [ ]* 5.3 Write property test for watcher and scanner agreement
    - **Property 6: Watcher filter agrees with the Scanner**
    - **Validates: Requirements 5.1, 5.2**
  - [ ] 5.4 Write example tests for ignore-file change notification and ignored-path drop
    - _Requirements: 5.2, 5.3_

- [ ] 6. Update the Dashboard
  - [ ] 6.1 Add `skipVcs` and `respectIgnoreFiles` to `adminTypes.ts`, `FormState`, and the submit payload in `RulesPage.tsx`
    - _Requirements: 6.6_
  - [ ] 6.2 Add the two switches and the warning note shown when the ignore switch is off
    - _Requirements: 6.5, 6.7_
  - [ ] 6.3 Update `AdminPages.test.tsx` for the toggles, payload, and note
    - _Requirements: 6.5, 6.6, 6.7_

- [ ] 7. Final checkpoint - all tests pass
  - Run backend and Dashboard tests. Ensure all tests pass, ask the user if questions arise.

## Task Dependency Graph

```json
{
"waves": [
  { "id": 0, "tasks": ["1.1"] },
  { "id": 1, "tasks": ["1.2", "1.3", "1.4", "1.5"] },
  { "id": 2, "tasks": ["2.1", "4.1"] },
  { "id": 3, "tasks": ["2.2", "2.3", "2.4", "2.5", "4.2", "4.3", "5.1"] },
  { "id": 4, "tasks": ["3", "4.4", "5.2", "6.1"] },
  { "id": 5, "tasks": ["5.3", "5.4", "6.2"] },
  { "id": 6, "tasks": ["6.3"] },
  { "id": 7, "tasks": ["7"] }
]
}
```

## Notes

- Tasks marked with `*` are optional property-based tests. Core implementation tasks are required.
- After upgrade, the first scan of rules with Git folders marks many entries deleted. The existing mass-delete safety stop may pause the first backup, and the user confirms it as usual.
