import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { App } from './App';
import { ApiClient } from './api/client';
import type { HubLike } from './api/hub';

function jsonResponse(status: number, body?: unknown) {
  return new Response(body === undefined ? null : JSON.stringify(body), { status });
}

class FakeHub implements HubLike {
  state = 'Disconnected';
  handlers = new Map<string, (...a: any[]) => void>();
  reconnected: (() => void)[] = [];
  reconnecting: (() => void)[] = [];
  invoked: string[] = [];
  on(m: string, h: (...a: any[]) => void) { this.handlers.set(m, h); }
  async invoke(m: string) {
    this.invoked.push(m);
    return { jobs: [{ id: 9, type: 2, ruleId: null, state: 1, attempt: 1, progress: null, createdAt: '', startedAt: null, finishedAt: null, error: null }], volumes: [] };
  }
  async start() { this.state = 'Connected'; }
  async stop() { this.state = 'Disconnected'; }
  onreconnecting(h: () => void) { this.reconnecting.push(h); }
  onreconnected(h: () => void) { this.reconnected.push(h); }
  onclose() {}
  emit(m: string, ...a: any[]) { act(() => this.handlers.get(m)!(...a)); }
}

function setup(status: { setupRequired: boolean; authenticated: boolean }, route = '/') {
  const calls: { url: string; init?: RequestInit }[] = [];
  const fetchImpl = async (url: string, init?: RequestInit) => {
    calls.push({ url, init });
    if (url === '/api/auth/status') return jsonResponse(200, { ...status, csrfToken: 'tok-status' });
    if (url === '/api/auth/login') return jsonResponse(200, { setupRequired: false, authenticated: true, csrfToken: 'tok-login' });
    if (url === '/api/auth/setup') return jsonResponse(200, { setupRequired: false, authenticated: true, csrfToken: 'tok-setup' });
    return jsonResponse(204);
  };
  const hub = new FakeHub();
  const api = new ApiClient({ fetchImpl });
  render(
    <MemoryRouter initialEntries={[route]}>
      <App api={api} createConnection={() => hub} />
    </MemoryRouter>,
  );
  return { calls, hub, api };
}

describe('App', () => {
  it('shows the login form when signed out and sends the CSRF token it received', async () => {
    const { calls } = setup({ setupRequired: false, authenticated: false });
    await userEvent.type(await screen.findByLabelText('Password'), 'correct horse battery');
    await userEvent.click(screen.getByRole('button', { name: 'Sign in' }));
    await screen.findByRole('navigation', { name: 'Main' });

    const login = calls.find((c) => c.url === '/api/auth/login')!;
    expect((login.init!.headers as Record<string, string>)['X-CSRF-TOKEN']).toBe('tok-status');
    expect(JSON.parse(login.init!.body as string)).toEqual({ password: 'correct horse battery' });
  });

  it('asks for a new password on first run and validates length', async () => {
    const { calls } = setup({ setupRequired: true, authenticated: false });
    await userEvent.type(await screen.findByLabelText('Password'), 'short');
    await userEvent.type(screen.getByLabelText('Confirm password'), 'short');
    await userEvent.click(screen.getByRole('button', { name: 'Set password' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('at least 12');
    expect(calls.some((c) => c.url === '/api/auth/setup')).toBe(false);
  });

  it.each([
    ['/', 'Overview'],
    ['/jobs', 'Jobs'],
    ['/volumes', 'Volumes'],
    ['/browser', 'Browser'],
    ['/duplicates', 'Duplicates'],
    ['/rules', 'Rules'],
    ['/bucket', 'Bucket'],
    ['/restore', 'Restore'],
    ['/settings', 'Settings'],
  ])('routes %s to the %s page', async (route, title) => {
    setup({ setupRequired: false, authenticated: true }, route);
    expect(await screen.findByRole('heading', { name: title })).toBeInTheDocument();
  });

  it('applies hub events and refreshes state when the connection comes back', async () => {
    const { hub } = setup({ setupRequired: false, authenticated: true });
    await waitFor(() => expect(screen.getByRole('status', { name: 'Connection status' })).toHaveTextContent('Live'));

    act(() => hub.reconnecting.forEach((h) => h()));
    expect(screen.getByRole('status', { name: 'Connection status' })).toHaveTextContent('Reconnecting');

    act(() => hub.reconnected.forEach((h) => h()));
    await waitFor(() => expect(hub.invoked).toContain('GetSnapshot'));
    expect(screen.getByRole('status', { name: 'Connection status' })).toHaveTextContent('Live');
  });
});
