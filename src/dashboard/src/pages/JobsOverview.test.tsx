import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { App } from '../App';
import { ApiClient } from '../api/client';
import type { HubLike } from '../api/hub';
import { allowedActions } from '../api/jobsApi';
import { formatBytes } from '../format';

const progress = { bytesDone: 1048576, bytesTotal: 4194304, filesDone: 3, filesTotal: 10, currentFile: 'a/b.txt', bytesPerSecond: 2048, eta: '00:01:30' };
const snapshot = {
  // Numeric and string enums are both accepted.
  jobs: [
    { id: 2, type: 'Backup', ruleId: 1, state: 'Running', attempt: 1, progress, createdAt: '', startedAt: null, finishedAt: null, error: null },
    { id: 1, type: 2, ruleId: 1, state: 4, attempt: 1, progress: null, createdAt: '', startedAt: null, finishedAt: null, error: 'boom' },
  ],
  volumes: [{ fsUuid: 'u1', label: 'Data', mountPath: '/mnt/data', isExternal: true, totalBytes: 2000, freeBytes: 500 }],
};

class FakeHub implements HubLike {
  state = 'Disconnected';
  handlers = new Map<string, (...a: any[]) => void>();
  on(m: string, h: (...a: any[]) => void) { this.handlers.set(m, h); }
  async invoke() { return snapshot; }
  async start() { this.handlers.get('Snapshot')?.(snapshot); }
  async stop() {}
  onreconnecting() {}
  onreconnected() {}
  onclose() {}
}

function setup(route: string) {
  const posts: { url: string; body: unknown }[] = [];
  const fetchImpl = async (url: string, init?: RequestInit) => {
    const json = (b: unknown) => new Response(JSON.stringify(b), { status: 200 });
    if (url === '/api/auth/status') return json({ setupRequired: false, authenticated: true, csrfToken: 't' });
    if (init?.method === 'POST') {
      posts.push({ url, body: init.body ? JSON.parse(init.body as string) : undefined });
      return new Response(null, { status: 202 });
    }
    if (url === '/api/rules')
      return json([{ id: 1, name: 'Photos', cron: '0 2 * * *', lastJob: { id: 1, state: 'Failed', finishedAt: null, error: null }, nextRunUtc: '2030-01-01T02:00:00Z' }]);
    if (url === '/api/jobs/1')
      return json({ job: snapshot.jobs[1], events: [{ at: '2030-01-01T00:00:00Z', level: 'Error', message: 'stored line' }], itemErrors: [{ path: 'x/y.bin', action: 'Upload', error: 'denied' }] });
    return new Response(null, { status: 204 });
  };
  const hub = new FakeHub();
  render(
    <MemoryRouter initialEntries={[route]}>
      <App api={new ApiClient({ fetchImpl })} createConnection={() => hub} />
    </MemoryRouter>,
  );
  return { posts };
}

describe('job actions by state', () => {
  it('allows only valid actions', () => {
    expect(allowedActions('Running')).toEqual(['pause', 'cancel']);
    expect(allowedActions('Paused')).toEqual(['resume']);
    expect(allowedActions('Failed')).toEqual(['retry']);
    expect(allowedActions('Succeeded')).toEqual([]);
    expect(allowedActions('Queued')).toEqual([]);
  });
  it('formats bytes', () => expect(formatBytes(1536)).toBe('1.5 KiB'));
});

describe('Overview', () => {
  it('shows volumes, running jobs, and rule results', async () => {
    setup('/');
    expect(await screen.findByText('/mnt/data')).toBeInTheDocument();
    expect(screen.getByText('Job #2')).toBeInTheDocument();
    expect(screen.getByText('a/b.txt')).toBeInTheDocument();
    expect(await screen.findByText('Photos')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Failed' })).toBeInTheDocument();
  });
});

describe('Jobs', () => {
  it('offers pause and cancel for a running job and posts the action', async () => {
    const { posts } = setup('/jobs');
    const row = (await screen.findByRole('link', { name: '#2' })).closest('tr')!;
    expect(within(row).queryByRole('button', { name: 'Retry' })).toBeNull();
    await userEvent.click(within(row).getByRole('button', { name: 'Pause' }));
    expect(posts).toEqual([{ url: '/api/jobs/2/pause', body: undefined }]);
  });

  it('shows log and file errors for a job and retries with mass delete confirmation', async () => {
    const { posts } = setup('/jobs/1');
    expect(await screen.findByText(/stored line/)).toBeInTheDocument();
    expect(screen.getByText(/x\/y.bin: denied/)).toBeInTheDocument();
    await userEvent.click(screen.getByLabelText('Confirm mass delete on retry'));
    await userEvent.click(screen.getByRole('button', { name: 'Retry' }));
    expect(posts).toEqual([{ url: '/api/jobs/1/retry', body: { confirmMassDelete: true } }]);
  });
});
