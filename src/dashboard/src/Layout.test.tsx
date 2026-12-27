import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { ConnectionStatus } from './api/hub';
import { Layout, NAV_ITEMS } from './Layout';

let liveStatus: ConnectionStatus = 'connected';

vi.mock('./auth/AuthContext', () => ({
  useAuth: () => ({ logout: vi.fn() }),
}));
vi.mock('./live/LiveContext', () => ({
  useLive: () => ({ status: liveStatus }),
}));

/** Stubs matchMedia so the `md` (min-width: 900px) query matches only when `desktop` is true. */
function stubMatchMedia(desktop: boolean) {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches: /min-width:\s*900px/.test(query) ? desktop : false,
    media: query,
    onchange: null,
    addEventListener: () => undefined,
    removeEventListener: () => undefined,
    addListener: () => undefined,
    removeListener: () => undefined,
    dispatchEvent: () => false,
  }));
}

function renderLayout(path = '/') {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route element={<Layout />}>
          {NAV_ITEMS.map((i) => (
            <Route key={i.to} path={i.to} element={<div>{`page ${i.label}`}</div>} />
          ))}
        </Route>
      </Routes>
    </MemoryRouter>,
  );
}

describe('Layout', () => {
  beforeEach(() => {
    liveStatus = 'connected';
    window.localStorage.clear();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  describe('at or above md', () => {
    beforeEach(() => stubMatchMedia(true));

    it('shows the nine navigation items in a Main landmark', () => {
      renderLayout();
      const nav = screen.getByRole('navigation', { name: 'Main' });
      const links = within(nav).getAllByRole('link');
      expect(links.map((l) => l.textContent)).toEqual([
        'Overview',
        'Jobs',
        'Volumes',
        'Browser',
        'Duplicates',
        'Rules',
        'Bucket',
        'Restore',
        'Settings',
      ]);
    });

    it('highlights only the item for the current route', () => {
      renderLayout('/jobs');
      const nav = screen.getByRole('navigation', { name: 'Main' });
      const active = within(nav)
        .getAllByRole('link')
        .filter((l) => l.classList.contains('active'));
      expect(active.map((l) => l.textContent)).toEqual(['Jobs']);
      expect(screen.getByRole('link', { name: 'Jobs' })).toHaveAttribute('aria-current', 'page');
    });

    it('does not keep Overview active on other routes', () => {
      renderLayout('/volumes');
      expect(screen.getByRole('link', { name: 'Overview' })).not.toHaveClass('active');
      expect(screen.getByRole('link', { name: 'Volumes' })).toHaveClass('active');
    });

    it('uses a permanent drawer without a menu button', () => {
      const { container } = renderLayout();
      expect(screen.queryByRole('button', { name: 'Open navigation' })).not.toBeInTheDocument();
      expect(container.querySelector('.MuiDrawer-docked')).not.toBeNull();
      expect(screen.getByRole('navigation', { name: 'Main' })).toBeVisible();
    });
  });

  describe('below md', () => {
    beforeEach(() => stubMatchMedia(false));

    it('hides navigation until the menu button is used', async () => {
      renderLayout();
      expect(screen.queryByRole('navigation', { name: 'Main' })).not.toBeInTheDocument();
      await userEvent.click(screen.getByRole('button', { name: 'Open navigation' }));
      const nav = await screen.findByRole('navigation', { name: 'Main' });
      expect(within(nav).getAllByRole('link')).toHaveLength(9);
    });

    it('closes the drawer after choosing an item', async () => {
      renderLayout();
      await userEvent.click(screen.getByRole('button', { name: 'Open navigation' }));
      const nav = await screen.findByRole('navigation', { name: 'Main' });
      await userEvent.click(within(nav).getByRole('link', { name: 'Rules' }));
      expect(await screen.findByText('page Rules')).toBeInTheDocument();
      await waitFor(() =>
        expect(screen.queryByRole('navigation', { name: 'Main' })).not.toBeInTheDocument(),
      );
    });
  });

  describe('connection status chip', () => {
    beforeEach(() => stubMatchMedia(true));

    const cases: [ConnectionStatus, string, string][] = [
      ['connected', 'Live', 'MuiChip-colorSuccess'],
      ['connecting', 'Connecting…', 'MuiChip-colorWarning'],
      ['reconnecting', 'Reconnecting…', 'MuiChip-colorWarning'],
      ['disconnected', 'Disconnected', 'MuiChip-colorError'],
    ];

    it.each(cases)('%s shows "%s" with class %s', (status, text, colorClass) => {
      liveStatus = status;
      renderLayout();
      const chip = screen.getByRole('status', { name: 'Connection status' });
      expect(chip).toHaveTextContent(text);
      expect(chip).toHaveClass(colorClass);
    });
  });
});
