import { act, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { App } from '../App';
import { ApiClient } from '../api/client';
import type { HubLike } from '../api/hub';
import { allowedActions } from '../api/jobsApi';
import { JOB_STATES, type JobState } from '../api/types';

// Validates: Requirements 11.1, 11.5, 11.6

const job = (id: number, state: string, extra: Record<string, unknown> = {}) => ({
  id, type: 'Backup', ruleId: null, state, attempt: 1, progress: null, createdAt: '', startedAt: null, finishedAt: null, error: null, ...extra,
});
const volume = (free: number) => ({ fsUuid: 'u1', label: 'Data', mountPath: '/mnt/data', isExternal: false, totalBytes: 2048, freeBytes: free });

class FakeHub implements HubLike {
  state = 'Disconnected';
  handlers = new Map<string, (...a: any[]) => void>();
  reconnected: (() => void)[] = [];
  snapshotOnInvoke: unknown = { jobs: [], volumes: [] };
  async start() { this.state = 'Connected'; }
  async stop() {}
  async invoke() { return this.snapshotOnInvoke; }
  on(m: string, h: (...a: any[]) => void) { this.handlers.set(m, h); }
  onreconnecting() {}
  onreconnected(h: () => void) { this.reconnected.push(h); }
  onclose() {}
  emit(m: string, ...a: any[]) { act(() => this.handlers.get(m)!(...a)); }
}

function setup(route: string, initial: unknown) {
  const hub = new FakeHub();
  hub.snapshotOnInvoke = initial;
  const fetchImpl = async (url: string) => {
    if (url === '/api/auth/status')
      return new Response(JSON.stringify({ setupRequired: false, authenticated: true, csrfToken: 't' }), { status: 200 });
    if (url === '/api/rules') return new Response('[]', { status: 200 });
    return new Response(null, { status: 204 });
  };
  render(
    <MemoryRouter initialEntries={[route]}>
      <App api={new ApiClient({ fetchImpl })} createConnection={() => hub} />
    </MemoryRouter>,
  );
  // The server pushes a Snapshot once connected.
  return waitFor(() => expect(hub.handlers.has('Snapshot')).toBe(true)).then(() => {
    hub.emit('Snapshot', initial);
    return hub;
  });
}

describe('live updates', () => {
  it('Overview reflects JobProgress, JobUpdated and VolumeChanged events', async () => {
    const hub = await setup('/', { jobs: [job(5, 'Running')], volumes: [volume(1024)] });
    expect(await screen.findByText('Job #5')).toBeInTheDocument();
    expect(screen.getByText('1.0 KiB', { selector: 'td' })).toBeInTheDocument();

    hub.emit('JobProgress', {
      jobId: 5, at: '2030-01-01T00:00:00Z',
      progress: { bytesDone: 10, bytesTotal: 100, filesDone: 1, filesTotal: 2, currentFile: 'live/file.txt', bytesPerSecond: 1, eta: null },
    });
    expect(screen.getByText('live/file.txt')).toBeInTheDocument();

    hub.emit('VolumeChanged', [volume(512)]);
    expect(screen.getByText('512 B', { selector: 'td' })).toBeInTheDocument();

    hub.emit('JobUpdated', { jobId: 5, at: '2030-01-01T00:01:00Z', state: 'Succeeded', error: null });
    expect(screen.queryByText('Job #5')).toBeNull();
    expect(screen.getByText('No jobs are running.')).toBeInTheDocument();
  });

  it('Jobs list changes state and available buttons as JobUpdated arrives', async () => {
    const hub = await setup('/jobs', { jobs: [job(7, 'Running')], volumes: [] });
    const row = () => screen.getByRole('link', { name: '#7' }).closest('tr')!;
    await screen.findByRole('link', { name: '#7' });
    expect(within(row()).getByRole('button', { name: 'Pause' })).toBeInTheDocument();

    hub.emit('JobUpdated', { jobId: 7, at: 'x', state: 'Paused', error: null });
    expect(within(row()).getByRole('button', { name: 'Resume' })).toBeInTheDocument();
    expect(within(row()).queryByRole('button', { name: 'Pause' })).toBeNull();

    hub.emit('JobUpdated', { jobId: 7, at: 'x', state: 'Failed', error: 'disk gone' });
    expect(within(row()).getByRole('button', { name: 'Retry' })).toBeInTheDocument();
    expect(within(row()).getByText('disk gone')).toBeInTheDocument();

    hub.emit('JobUpdated', { jobId: 7, at: 'x', state: 'Succeeded', error: null });
    expect(within(row()).queryByRole('button')).toBeNull();
  });

  it('re-applies the Snapshot after a reconnect, replacing stale state', async () => {
    const hub = await setup('/jobs', { jobs: [job(1, 'Running')], volumes: [] });
    await screen.findByRole('link', { name: '#1' });

    hub.snapshotOnInvoke = { jobs: [job(1, 'Succeeded'), job(2, 'Paused')], volumes: [] };
    act(() => hub.reconnected.forEach((h) => h()));

    const row2 = (await screen.findByRole('link', { name: '#2' })).closest('tr')!;
    expect(within(row2).getByRole('button', { name: 'Resume' })).toBeInTheDocument();
    const row1 = screen.getByRole('link', { name: '#1' }).closest('tr')!;
    expect(within(row1).queryByRole('button')).toBeNull();
  });
});

describe('allowedActions per state', () => {
  const expected: Record<JobState, string[]> = {
    Queued: [], Running: ['pause', 'cancel'], Paused: ['resume'], Succeeded: [], Failed: ['retry'], Cancelled: [],
  };
  it.each(JOB_STATES)('%s', (state) => expect(allowedActions(state)).toEqual(expected[state]));

  it.each(JOB_STATES)('renders exactly the allowed buttons for a %s job', async (state) => {
    await setup('/jobs', { jobs: [job(3, state)], volumes: [] });
    const row = (await screen.findByRole('link', { name: '#3' })).closest('tr')!;
    const labels = within(row).queryAllByRole('button').map((b) => b.textContent!.toLowerCase());
    expect(labels).toEqual(expected[state]);
  });
});
