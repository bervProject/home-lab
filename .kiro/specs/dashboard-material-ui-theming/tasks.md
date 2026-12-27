# Implementation Plan

## Overview

Add Material UI to the Dashboard in `src/dashboard`, with light, dark, and system color modes, persisted in `localStorage`. The work is TypeScript. Pure color mode logic comes first, then the themes and provider, then the App_Shell, then the pages, one file group at a time so existing tests keep passing.

## Tasks

- [x] 1. Add dependencies and fonts
  - Add `@mui/material`, `@mui/icons-material`, `@emotion/react`, `@emotion/styled`, `@fontsource/roboto` as dependencies and `fast-check` as a dev dependency in `src/dashboard/package.json`, and update the lock file
  - Confirm `npm run build` still passes before any code change
  - _Requirements: 1.1, 9.4, 10.1_

- [x] 2. Implement color mode logic
  - [x] 2.1 Create `src/theme/colorMode.ts`
    - Export `ColorMode`, `Scheme`, `COLOR_MODE_STORAGE_KEY`, `parseColorMode`, `resolveScheme`, `readStoredMode`, `writeStoredMode`
    - Wrap all `localStorage` access in `try`/`catch`; reads fall back to `system`, writes return `false`
    - _Requirements: 3.1, 3.2, 3.3, 4.3, 4.4, 4.5, 5.1, 5.2, 5.3, 5.4_
  - [x] 2.2 Write property test for scheme resolution
    - **Property 1: Scheme resolution**
    - **Validates: Requirements 3.2, 3.3, 4.3, 4.4, 4.5**
  - [x] 2.3 Write property test for stored mode round trip
    - **Property 2: Stored mode round trip**
    - **Validates: Requirements 5.1, 5.2**
  - [x] 2.4 Write property test for invalid or missing stored values
    - **Property 3: Invalid or missing stored values fall back to system**
    - **Validates: Requirements 3.1, 5.3**
  - [x] 2.5 Write property test for storage failure
    - **Property 4: Storage failure is contained**
    - **Validates: Requirements 5.4**

- [x] 3. Implement themes, provider, and toggle
  - [x] 3.1 Create `src/theme/themes.ts` with `lightTheme` and `darkTheme`
    - Share primary and secondary palette, typography, shape, and component defaults; differ only in `palette.mode` and neutral background and text values
    - _Requirements: 2.1, 2.2, 2.3, 2.4, 2.5_
  - [x] 3.2 Create `src/theme/AppThemeProvider.tsx`
    - Add `ColorModeContext` (with a default value), `useColorMode`, and `AppThemeProvider`
    - Initialize mode synchronously from storage, use `useMediaQuery` with `noSsr: true`, render `ThemeProvider` and `CssBaseline enableColorScheme`
    - Persist on `setMode` without blocking state when the write fails
    - _Requirements: 1.2, 1.3, 3.1, 3.2, 3.3, 3.4, 5.1, 5.2, 5.4, 6.1, 6.2_
  - [x] 3.3 Create `src/theme/ColorModeToggle.tsx`
    - `ToggleButtonGroup` with Light, Dark, and System buttons, accessible names, selected state, and null-change guard
    - _Requirements: 4.2, 4.3, 4.4, 4.5, 4.6, 4.7_
  - [x] 3.4 Write component tests for the provider and toggle
    - Cover default `system`, OS preference change, each option, persistence, stored value on startup, `color-scheme` on the root element, accessible name, keyboard operation
    - _Requirements: 3.4, 4.2, 4.6, 4.7, 5.1, 5.2, 6.1, 6.2_
  - [x] 3.5 Write contrast test for both themes
    - Compute WCAG contrast of `text.primary` against `background.default` and `background.paper`; assert at least 4.5
    - _Requirements: 2.5_

- [x] 4. Checkpoint: provider and logic
  - Run `npm test` in `src/dashboard`; ensure all tests pass and ask the user if questions arise

- [x] 5. Build the App_Shell
  - [x] 5.1 Restyle `src/Layout.tsx`
    - `AppBar` and `Toolbar` header with menu button, title, status `Chip`, `ColorModeToggle`, and `Sign out`
    - Responsive `Drawer` (temporary below `md`, permanent at and above `md`) with the nine existing items, active route highlight, `aria-label="Main"`, and drawer close on navigate
    - Keep `role="status"` and `aria-label="Connection status"`; map connection states to `success`, `warning`, `error` colors
    - _Requirements: 4.1, 7.1, 7.2, 7.5, 8.1, 8.2, 9.1, 9.2_
  - [x] 5.2 Wire the provider in `src/main.tsx`
    - Import Roboto 400, 500, 700 CSS and wrap `BrowserRouter` in `AppThemeProvider`
    - _Requirements: 1.2, 1.3, 10.1, 10.2_
  - [x] 5.3 Write layout tests
    - Nine navigation items, active highlight, status color per state, drawer behavior below and at or above `md` with a stubbed `matchMedia`
    - _Requirements: 7.2, 7.5, 8.1, 8.2_

- [x] 6. Restyle pages with Material UI
  - [x] 6.1 Restyle `LoginPage.tsx` and the `Gate` states in `App.tsx`
    - Centered `Container` and `Paper`, `TextField` for `Password` and `Confirm password`, `Alert` with `role="alert"`, `Button`, loading and error states
    - Keep form `aria-label`, labels, and button text; run `App.test.tsx`
    - _Requirements: 7.3, 9.1, 9.2_
  - [x] 6.2 Restyle `JobWidgets.tsx` and `JobsPage.tsx`
    - `LinearProgress` with `aria-label="Progress"`, `Stack`, `Checkbox`, `Button`, `Table` in `TableContainer`, readable job log in both themes
    - Run `JobsOverview.test.tsx` and `LiveUpdates.test.tsx`
    - _Requirements: 7.4, 7.6, 8.3, 9.1, 9.2_
  - [x] 6.3 Restyle `DiskPages.tsx`, `OverviewPage.tsx`, and `Placeholders.tsx`
    - MUI `Table`, `TableContainer` with horizontal scroll, `TextField`, `Select`, `Button`, `Typography`
    - Run `DiskPages.test.tsx`
    - _Requirements: 7.4, 8.3, 9.1, 9.2_
  - [x] 6.4 Restyle `RulesPage.tsx`, `SettingsPage.tsx`, `RestorePage.tsx`, and `BucketPage.tsx`
    - MUI form fields, tables in `TableContainer`, buttons, headings
    - Run `AdminPages.test.tsx`
    - _Requirements: 7.4, 8.3, 9.1, 9.2_
  - [x] 6.5 Add an offline asset check script
    - Scan the `dist` output for `http://` or `https://` font or stylesheet URLs and fail if any are found
    - _Requirements: 10.1, 10.2_

- [x] 7. Final checkpoint
  - Run `npm test` and `npm run build` in `src/dashboard`; review both themes manually in `npm run dev`; ensure all tests pass and ask the user if questions arise
  - _Requirements: 9.3, 9.4_

## Notes

- Tasks marked with `*` are optional and can be skipped for a faster first pass.
- Property tests use fast-check with at least 100 iterations and map one test to each design property.
- Existing tests must pass unchanged; do not edit them to fit the new markup unless the user approves.

## Task Dependency Graph

```json
{
  "waves": [
    { "id": 0, "tasks": ["1"] },
    { "id": 1, "tasks": ["2.1", "3.1"] },
    { "id": 2, "tasks": ["2.2", "2.3", "2.4", "2.5", "3.2"] },
    { "id": 3, "tasks": ["3.3", "3.5"] },
    { "id": 4, "tasks": ["3.4", "5.1", "5.2"] },
    { "id": 5, "tasks": ["4", "5.3", "6.1", "6.2", "6.3", "6.4"] },
    { "id": 6, "tasks": ["6.5"] },
    { "id": 7, "tasks": ["7"] }
  ]
}
```
