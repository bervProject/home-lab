import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { AppThemeProvider, useColorMode } from './AppThemeProvider';
import { ColorModeToggle } from './ColorModeToggle';
import { COLOR_MODE_STORAGE_KEY } from './colorMode';

type Listener = (e: MediaQueryListEvent) => void;

let systemDark = false;
const listeners = new Set<Listener>();

function stubMatchMedia() {
  vi.stubGlobal('matchMedia', (query: string) => ({
    get matches() {
      return query.includes('prefers-color-scheme: dark') ? systemDark : false;
    },
    media: query,
    onchange: null,
    addEventListener: (_: string, l: Listener) => listeners.add(l),
    removeEventListener: (_: string, l: Listener) => listeners.delete(l),
    addListener: (l: Listener) => listeners.add(l),
    removeListener: (l: Listener) => listeners.delete(l),
    dispatchEvent: () => false,
  }));
}

function setSystemDark(value: boolean) {
  systemDark = value;
  act(() => {
    listeners.forEach((l) => l({ matches: value } as MediaQueryListEvent));
  });
}

function Probe() {
  const { mode, scheme } = useColorMode();
  return <div data-testid="probe">{`${mode}:${scheme}`}</div>;
}

function renderApp() {
  return render(
    <AppThemeProvider>
      <ColorModeToggle />
      <Probe />
    </AppThemeProvider>,
  );
}

const probe = () => screen.getByTestId('probe').textContent;
const rootColorScheme = () =>
  Array.from(document.querySelectorAll('style'))
    .map((s) => s.textContent ?? '')
    .join('\n')
    .match(/color-scheme:\s*(light|dark)/g)
    ?.pop()
    ?.replace(/color-scheme:\s*/, '');

describe('AppThemeProvider and ColorModeToggle', () => {
  beforeEach(() => {
    systemDark = false;
    listeners.clear();
    window.localStorage.clear();
    stubMatchMedia();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    window.localStorage.clear();
  });

  it('defaults to system mode and follows a light OS preference (3.1, 3.3)', () => {
    renderApp();
    expect(probe()).toBe('system:light');
    expect(screen.getByRole('button', { name: 'System' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('uses dark when mode is system and the OS prefers dark (3.2)', () => {
    systemDark = true;
    renderApp();
    expect(probe()).toBe('system:dark');
  });

  it('switches theme when the OS preference changes without reload (3.4)', () => {
    renderApp();
    setSystemDark(true);
    expect(probe()).toBe('system:dark');
    setSystemDark(false);
    expect(probe()).toBe('system:light');
  });

  it('applies each option and marks it as selected (4.2, 4.6)', async () => {
    const user = userEvent.setup();
    systemDark = true;
    renderApp();

    await user.click(screen.getByRole('button', { name: 'Light' }));
    expect(probe()).toBe('light:light');
    expect(screen.getByRole('button', { name: 'Light' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: 'System' })).toHaveAttribute('aria-pressed', 'false');

    await user.click(screen.getByRole('button', { name: 'Dark' }));
    expect(probe()).toBe('dark:dark');
    expect(screen.getByRole('button', { name: 'Dark' })).toHaveAttribute('aria-pressed', 'true');

    await user.click(screen.getByRole('button', { name: 'System' }));
    expect(probe()).toBe('system:dark');
    expect(screen.getByRole('button', { name: 'System' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('persists the selected mode to storage (5.1)', async () => {
    const user = userEvent.setup();
    renderApp();
    await user.click(screen.getByRole('button', { name: 'Dark' }));
    expect(window.localStorage.getItem(COLOR_MODE_STORAGE_KEY)).toBe('dark');
    await user.click(screen.getByRole('button', { name: 'Light' }));
    expect(window.localStorage.getItem(COLOR_MODE_STORAGE_KEY)).toBe('light');
  });

  it('applies the stored mode on startup (5.2)', () => {
    window.localStorage.setItem(COLOR_MODE_STORAGE_KEY, 'dark');
    renderApp();
    expect(probe()).toBe('dark:dark');
    expect(screen.getByRole('button', { name: 'Dark' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('sets color-scheme on the root element and updates it on change (6.1, 6.2)', async () => {
    const user = userEvent.setup();
    renderApp();
    expect(rootColorScheme()).toBe('light');
    await user.click(screen.getByRole('button', { name: 'Dark' }));
    expect(rootColorScheme()).toBe('dark');
    await user.click(screen.getByRole('button', { name: 'Light' }));
    expect(rootColorScheme()).toBe('light');
  });

  it('exposes an accessible name for the group and each option (4.7)', () => {
    renderApp();
    expect(screen.getByRole('group', { name: 'Color mode' })).toBeInTheDocument();
    for (const name of ['Light', 'Dark', 'System']) {
      expect(screen.getByRole('button', { name })).toBeInTheDocument();
    }
  });

  it('is operable with the keyboard (4.7)', async () => {
    const user = userEvent.setup();
    renderApp();
    await user.tab();
    expect(screen.getByRole('button', { name: 'Light' })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(probe()).toBe('light:light');
    // The group uses a roving tabindex, so arrow keys move between options.
    await user.keyboard('{ArrowRight}');
    expect(screen.getByRole('button', { name: 'Dark' })).toHaveFocus();
    await user.keyboard(' ');
    expect(probe()).toBe('dark:dark');
  });
});
