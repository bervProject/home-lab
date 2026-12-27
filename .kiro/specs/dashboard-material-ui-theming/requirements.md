# Requirements Document

## Introduction

The Backup Manager Dashboard currently ships with no stylesheet, so it renders with browser default styles (black text on a white background). This feature adds Material UI to the Dashboard and provides a light theme and a dark theme. The Dashboard follows the operating system color preference by default, and the user can override it.

## Glossary

- **Dashboard**: The React single-page application in `src/dashboard`, built with Vite and served by the Host.
- **Host**: The ASP.NET service that serves the built Dashboard files as static content.
- **Theme**: A Material UI theme object defining palette, typography, and component defaults.
- **Light_Theme**: The Theme with a light palette.
- **Dark_Theme**: The Theme with a dark palette.
- **Color_Mode**: The user's selection, one of `light`, `dark`, or `system`.
- **Theme_Provider**: The Dashboard component that supplies the active Theme to all pages.
- **Mode_Toggle**: The header control used to change the Color_Mode.
- **App_Shell**: The Layout component containing the header, main navigation, and content area.
- **Page**: A routed view of the Dashboard (Login, Overview, Jobs, Volumes, Browser, Duplicates, Rules, Bucket, Restore, Settings).
- **System_Preference**: The value of the `prefers-color-scheme` media query reported by the browser.
- **Preference_Store**: The browser `localStorage` entry that holds the Color_Mode.

## Requirements

### Requirement 1: Material UI Adoption

**User Story:** As a Dashboard user, I want the Dashboard to use Material UI, so that it has a consistent, modern appearance instead of browser default styles.

#### Acceptance Criteria

1. THE Dashboard SHALL include Material UI and its required styling engine as runtime dependencies in `package.json`.
2. THE Dashboard SHALL render every Page inside the Theme_Provider.
3. THE Dashboard SHALL apply a CSS baseline so that the page background and text color follow the active Theme.
4. THE Dashboard SHALL define all styling through the Theme and Material UI components, with no reliance on browser default colors.

### Requirement 2: Light and Dark Themes

**User Story:** As a Dashboard user, I want both a light and a dark theme, so that I can read the Dashboard comfortably in any lighting.

#### Acceptance Criteria

1. THE Dashboard SHALL provide a Light_Theme and a Dark_Theme.
2. THE Light_Theme SHALL use a palette mode of `light`.
3. THE Dark_Theme SHALL use a palette mode of `dark`.
4. THE Dashboard SHALL define the same primary and secondary palette colors, typography, and shape settings in both Themes.
5. THE Dashboard SHALL meet a text contrast ratio of at least 4.5:1 for body text in both Themes.

### Requirement 3: System Preference Default

**User Story:** As a Dashboard user, I want the Dashboard to follow my operating system setting by default, so that I do not have to configure it.

#### Acceptance Criteria

1. THE Preference_Store SHALL default the Color_Mode to `system` when no stored value exists.
2. WHILE the Color_Mode is `system` and the System_Preference is `dark`, THE Theme_Provider SHALL apply the Dark_Theme.
3. WHILE the Color_Mode is `system` and the System_Preference is not `dark`, THE Theme_Provider SHALL apply the Light_Theme.
4. WHEN the System_Preference changes while the Color_Mode is `system`, THE Theme_Provider SHALL switch to the matching Theme without a page reload.

### Requirement 4: Manual Color Mode Selection

**User Story:** As a Dashboard user, I want to choose light, dark, or system mode, so that I can override the operating system setting.

#### Acceptance Criteria

1. THE App_Shell SHALL display the Mode_Toggle in the header.
2. THE Mode_Toggle SHALL offer the options `light`, `dark`, and `system`.
3. WHEN the user selects `light`, THE Theme_Provider SHALL apply the Light_Theme.
4. WHEN the user selects `dark`, THE Theme_Provider SHALL apply the Dark_Theme.
5. WHEN the user selects `system`, THE Theme_Provider SHALL apply the Theme that matches the System_Preference.
6. THE Mode_Toggle SHALL indicate the currently selected Color_Mode.
7. THE Mode_Toggle SHALL expose an accessible name and be operable with the keyboard.

### Requirement 5: Preference Persistence

**User Story:** As a Dashboard user, I want my choice remembered, so that I do not have to select it on every visit.

#### Acceptance Criteria

1. WHEN the user changes the Color_Mode, THE Dashboard SHALL write the new value to the Preference_Store.
2. WHEN the Dashboard starts and the Preference_Store holds a valid Color_Mode, THE Theme_Provider SHALL apply the Theme for that Color_Mode.
3. IF the Preference_Store holds a value that is not `light`, `dark`, or `system`, THEN THE Dashboard SHALL treat the Color_Mode as `system`.
4. IF the Preference_Store is unavailable or throws on access, THEN THE Dashboard SHALL keep the Color_Mode in memory for the session and continue to operate.

### Requirement 6: Flash-Free Theme Loading

**User Story:** As a Dashboard user, I want to avoid a flash of the wrong theme on load, so that the page does not flicker between light and dark.

#### Acceptance Criteria

1. WHEN the Dashboard first renders, THE Theme_Provider SHALL apply the resolved Theme before the first visible paint.
2. WHEN the Color_Mode changes, THE Dashboard SHALL update the browser `color-scheme` so that native controls and scrollbars match the active Theme.

### Requirement 7: Material UI Layout and Pages

**User Story:** As a Dashboard user, I want the App_Shell and all Pages styled with Material UI components, so that navigation and content look cohesive.

#### Acceptance Criteria

1. THE App_Shell SHALL render the header with the Material UI AppBar and Toolbar components.
2. THE App_Shell SHALL render the main navigation with the existing nine navigation items and highlight the item for the current route.
3. THE Login Page SHALL render its form with Material UI text fields and a button, centered in the viewport.
4. THE Dashboard SHALL render buttons, form fields, tables, and progress indicators on every Page with Material UI components.
5. THE Dashboard SHALL render the connection status with a color that distinguishes connected, reconnecting, and disconnected states in both Themes.
6. THE Dashboard SHALL keep the job progress indicator and job log readable in both Themes.

### Requirement 8: Responsive Layout

**User Story:** As a Dashboard user on a small screen, I want the layout to adapt, so that I can use the Dashboard on a phone or tablet.

#### Acceptance Criteria

1. WHILE the viewport width is below the Material UI `md` breakpoint, THE App_Shell SHALL present the main navigation in a collapsible drawer.
2. WHILE the viewport width is at or above the Material UI `md` breakpoint, THE App_Shell SHALL present the main navigation as a persistent side panel.
3. WHILE the viewport width is below the Material UI `md` breakpoint, THE Dashboard SHALL allow tables to scroll horizontally instead of overflowing the page.

### Requirement 9: Behavior and Test Preservation

**User Story:** As a developer, I want the existing behavior and tests preserved, so that restyling does not break the Dashboard.

#### Acceptance Criteria

1. THE Dashboard SHALL keep the existing routes, navigation labels, and button labels unchanged.
2. THE Dashboard SHALL keep the existing accessible roles and names that current unit and end-to-end tests query.
3. WHEN the Dashboard unit tests run, THE Dashboard SHALL pass all existing tests together with the new theming tests.
4. WHEN `npm run build` runs in `src/dashboard`, THE Dashboard SHALL pass the TypeScript check and produce the production bundle.

### Requirement 10: Offline Asset Loading

**User Story:** As the Host operator, I want the styled Dashboard to load without external network access, so that it works on an isolated home network.

#### Acceptance Criteria

1. THE Dashboard SHALL bundle its fonts and icons locally, with no request to a third-party host at runtime.
2. THE Dashboard SHALL load all styles and scripts from the Host web root.
