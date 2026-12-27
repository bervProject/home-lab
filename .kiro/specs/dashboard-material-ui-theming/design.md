# Design Document

## Overview

The Dashboard has no stylesheet, so it renders with browser defaults. This design adds Material UI (MUI) with a light and a dark theme, a three-way color mode (`light`, `dark`, `system`), persistence in `localStorage`, and a responsive App_Shell.

Key decisions:

| Decision | Choice | Reason |
| --- | --- | --- |
| Component library | MUI v7 (`@mui/material`, `@emotion/react`, `@emotion/styled`, `@mui/icons-material`) | Requested by the user. Emotion is MUI's default styling engine. |
| Theme switching | Two `createTheme` objects, one per scheme, swapped by a small custom `AppThemeProvider` | Gives full control over storage validation (Requirements 5.3, 5.4) and keeps the logic in pure, testable functions. MUI's built-in color-scheme storage does not let us guarantee that behavior. |
| Flash prevention | Synchronous initial state (`localStorage` read in a `useState` initializer, `useMediaQuery` with `noSsr: true`) | The Dashboard is a client-only Vite SPA, so no server-rendered markup exists to mismatch. The first render already uses the right theme. |
| Native control colors | `CssBaseline enableColorScheme` | Sets the CSS `color-scheme` per active theme, so scrollbars and native controls match. |
| Fonts and icons | `@fontsource/roboto` and `@mui/icons-material`, both bundled by Vite | No third-party request at runtime (Requirement 10). |
| Test safety | Keep semantic HTML roles, labels, and text. A default context lets components render without the provider | Existing tests query by role and label and render `App` without a theme provider (Requirement 9). |

## Architecture

```mermaid
flowchart TD
  main[main.tsx] --> ATP[AppThemeProvider]
  ATP --> TP[MUI ThemeProvider]
  ATP --> CB[CssBaseline enableColorScheme]
  ATP --> CMC[ColorModeContext]
  ATP --> LS[(localStorage)]
  ATP --> MQ[prefers-color-scheme media query]
  TP --> BR[BrowserRouter]
  BR --> App
  App --> Gate
  Gate --> Login[LoginPage]
  Gate --> Shell[Layout / App_Shell]
  Shell --> Toggle[ColorModeToggle]
  Toggle --> CMC
  Shell --> Pages[Pages via Outlet]
```

`AppThemeProvider` owns the Color_Mode state. It resolves the mode to a scheme (`light` or `dark`), picks the matching theme, and exposes `{ mode, setMode }` through `ColorModeContext`.

## Components and Interfaces

All new files are under `src/dashboard/src/theme/`, except where noted.

### `colorMode.ts` (pure logic)

```ts
export type ColorMode = 'light' | 'dark' | 'system';
export type Scheme = 'light' | 'dark';
export const COLOR_MODE_STORAGE_KEY = 'backup-manager.colorMode';

/** Returns the value if it is a valid ColorMode, otherwise 'system'. */
export function parseColorMode(raw: unknown): ColorMode;

/** Maps a mode and the OS preference to the scheme to render. */
export function resolveScheme(mode: ColorMode, systemPrefersDark: boolean): Scheme;

/** Reads the stored mode. Returns 'system' when absent, invalid, or storage throws. */
export function readStoredMode(storage?: Pick<Storage, 'getItem'>): ColorMode;

/** Writes the mode. Returns false instead of throwing when storage is unavailable. */
export function writeStoredMode(mode: ColorMode, storage?: Pick<Storage, 'setItem'>): boolean;
```

`storage` defaults to `window.localStorage`, accessed inside a `try` block, because merely touching `localStorage` can throw in some privacy modes.

### `themes.ts`

```ts
export const lightTheme: Theme; // createTheme({ palette: { mode: 'light', ...shared } , ...shared })
export const darkTheme: Theme;  // createTheme({ palette: { mode: 'dark',  ...shared } , ...shared })
```

Both themes spread the same shared options for `palette.primary`, `palette.secondary`, `typography`, `shape`, and `components` defaults (for example `MuiButton` `disableElevation`, `MuiTextField` `size: 'small'`, `MuiTable` `size: 'small'`). Only `palette.mode` and the neutral `background` and `text` values differ. Text and background pairs are chosen so body text meets 4.5:1 contrast.

### `AppThemeProvider.tsx`

```ts
export interface ColorModeContextValue {
  mode: ColorMode;
  scheme: Scheme;
  setMode: (mode: ColorMode) => void;
}
export const ColorModeContext: React.Context<ColorModeContextValue>; // default { mode: 'system', scheme: 'light', setMode: () => {} }
export function useColorMode(): ColorModeContextValue;
export function AppThemeProvider({ children }: { children: ReactNode }): JSX.Element;
```

Behavior:

- Initial `mode` comes from `readStoredMode()` in a `useState` initializer.
- `systemPrefersDark` comes from `useMediaQuery('(prefers-color-scheme: dark)', { noSsr: true })`. The hook subscribes to changes, so a system change re-renders the provider without a reload.
- `scheme = resolveScheme(mode, systemPrefersDark)`.
- `setMode` updates state and calls `writeStoredMode`. A failed write does not affect state, so the mode stays in memory for the session.
- Renders `<ThemeProvider theme={scheme === 'dark' ? darkTheme : lightTheme}><CssBaseline enableColorScheme />{children}</ThemeProvider>` inside `ColorModeContext.Provider`.

### `ColorModeToggle.tsx`

A `ToggleButtonGroup` (`exclusive`, `size="small"`, `aria-label="Color mode"`) with three `ToggleButton`s. Each button has an icon (`LightMode`, `DarkMode`, `SettingsBrightness`) and an `aria-label` (`Light`, `Dark`, `System`). The selected value comes from `useColorMode().mode`. `onChange` ignores `null` (clicking the selected button) and otherwise calls `setMode`. The group is keyboard operable because MUI toggle buttons are native buttons.

### `Layout.tsx` (modified)

- `AppBar` (position `fixed`) containing a `Toolbar` with: a menu `IconButton` (visible below `md`), the title `Backup Manager`, a connection status `Chip`, `ColorModeToggle`, and the existing `Sign out` button.
- Navigation: `Drawer` with `variant="permanent"` at or above `md` and `variant="temporary"` below `md`. The drawer content is a `List` of `ListItemButton` components rendered as `NavLink` with the existing labels and `end` on Overview. The active route uses the `selected` state from `NavLink`'s active class through `useMatch` or the `NavLink` render function.
- The `nav` landmark keeps `aria-label="Main"`. The status element keeps `role="status"` and `aria-label="Connection status"`.
- Status `Chip` color: `connected` is `success`, `connecting` and `reconnecting` are `warning`, `disconnected` is `error`.
- Content area: `Box component="main"` with an offset for the app bar and (at `md` and above) the drawer width.
- Mobile drawer closes after a navigation item is chosen.

### Page restyling

| Area | Change |
| --- | --- |
| `LoginPage.tsx` | `Container maxWidth="xs"` centered vertically, `Paper`, `TextField type="password"` (label `Password`, `Confirm password`), `Alert` for errors with `role="alert"` retained, `Button type="submit"`. The form keeps its `aria-label`. |
| `App.tsx` `Gate` | `CircularProgress` plus the `Loading…` text with `role="status"`. Error state uses `Alert` and `Button`. |
| `JobWidgets.tsx` | `ProgressView` uses `LinearProgress variant="determinate"` with `aria-label="Progress"` and a `Typography`/`dl` for details. `JobActions` uses `Stack`, `FormControlLabel` + `Checkbox`, and `Button`s with the same labels. |
| `JobsPage.tsx` | `Table` inside `TableContainer`. The job log uses a `Paper` with a monospace, scrollable list. |
| `DiskPages.tsx`, `RulesPage.tsx`, `SettingsPage.tsx`, `RestorePage.tsx`, `BucketPage.tsx`, `OverviewPage.tsx`, `Placeholders.tsx` | Replace native `table`, `input`, `select`, `button` with MUI `Table`, `TextField`, `Select`/`TextField select`, `Button`. Wrap every table in a `TableContainer` with `overflowX: auto`. Headings use `Typography`. |

Rendering rule for tests: where a page test uses `getByRole`/`getByLabelText`/`getByText`, the replacement must keep the same role, accessible name, and text. Pages are migrated one at a time, running that page's tests after each.

### `main.tsx` (modified)

Imports the Roboto font weights (`@fontsource/roboto/400.css`, `500.css`, `700.css`) and wraps `BrowserRouter` in `AppThemeProvider`.

## Data Models

| Name | Type | Storage |
| --- | --- | --- |
| `ColorMode` | `'light' \| 'dark' \| 'system'` | `localStorage` key `backup-manager.colorMode`, stored as the plain string |
| `Scheme` | `'light' \| 'dark'` | Derived, not stored |
| `ColorModeContextValue` | `{ mode, scheme, setMode }` | In-memory React context |

## Error Handling

| Situation | Handling |
| --- | --- |
| No stored value | `readStoredMode` returns `'system'`. |
| Stored value is not `light`, `dark`, or `system` | `parseColorMode` returns `'system'`. The bad value is overwritten on the next change. |
| `localStorage` access throws on read | `readStoredMode` catches and returns `'system'`. |
| `localStorage` access throws on write (quota, privacy mode) | `writeStoredMode` catches and returns `false`. State still updates, so the mode holds for the session. |
| `matchMedia` unavailable (older test environments) | `useMediaQuery` returns `false`, which resolves `system` to light. |
| Component rendered without `AppThemeProvider` | `ColorModeContext` default value is used, and MUI uses its default theme. |

## Testing Strategy

- **Property-based tests** (Vitest + fast-check, at least 100 iterations each) cover the pure functions in `colorMode.ts`: mode parsing, scheme resolution, and the storage round trip, including a throwing storage stub.
- **Component tests** (Vitest + Testing Library, with `matchMedia` stubbed) cover `AppThemeProvider` and `ColorModeToggle`: default `system`, OS preference changes, selecting each option, persistence on change, stored value applied on startup, `color-scheme` set on the root element, toggle accessible name and keyboard operation.
- **Layout tests** cover the nine navigation items and active highlight, connection status color per state, and drawer behavior at widths below and at or above `md` (stub `matchMedia` for the `md` query).
- **Existing tests** (`App.test.tsx`, `JobsOverview.test.tsx`, `DiskPages.test.tsx`, `AdminPages.test.tsx`, `LiveUpdates.test.tsx`, `client.test.ts`, `liveState.test.ts`) must pass unchanged, which verifies Requirement 9.
- **Contrast check** is a unit test computing the WCAG contrast ratio between `text.primary` and `background.default` and between `text.primary` and `background.paper` for each theme (4.5:1 minimum).
- **Build check**: `npm run build` runs the TypeScript check and the production bundle. A script step confirms `dist` contains no `http(s)://` font or stylesheet URL (Requirement 10).
- **Visual and end-to-end checks**: the existing Playwright flow runs against the new UI. Visual appearance is reviewed manually in both themes, since pixel output is not suited to property tests.
- **Dependencies**: add `@mui/material`, `@mui/icons-material`, `@emotion/react`, `@emotion/styled`, `@fontsource/roboto` as dependencies and `fast-check` as a dev dependency.


## Correctness Properties

A property is a statement that holds for every valid input. The library is fast-check, run through Vitest with at least 100 iterations per property. Each property maps to one test. Criteria classified as examples, integration, or smoke checks are covered by the Testing Strategy above.

### Property 1: Scheme resolution

*For any* Color_Mode and any System_Preference value, `resolveScheme` returns `light` when the mode is `light`, `dark` when the mode is `dark`, and `dark` when the mode is `system` and the System_Preference is dark, otherwise `light`.

**Validates: Requirements 3.2, 3.3, 4.3, 4.4, 4.5**

### Property 2: Stored mode round trip

*For any* valid Color_Mode, writing it with `writeStoredMode` and then reading it with `readStoredMode` from the same storage returns the same Color_Mode.

**Validates: Requirements 5.1, 5.2**

### Property 3: Invalid or missing stored values fall back to system

*For any* string that is not `light`, `dark`, or `system`, and for an absent value, `parseColorMode` and `readStoredMode` return `system`.

**Validates: Requirements 3.1, 5.3**

### Property 4: Storage failure is contained

*For any* Color_Mode, when the storage object throws on every access, `readStoredMode` returns `system` and `writeStoredMode` returns `false`, and neither call throws.

**Validates: Requirements 5.4**
