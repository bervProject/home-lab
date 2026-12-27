import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { App } from '../App';
import { ApiClient } from '../api/client';
import type { HubLike } from '../api/hub';

const json = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status });

const hub: HubLike = {
  state: 'Disconnected',
  on() {},
  async invoke() { return { jobs: [], volumes: [] } as never; },
  async start() {},
  async stop() {},
  onreconnecting() {},
  onreconnected() {},
  onclose() {},
} as unknown as HubLike;

const rule = {
  id: 3, name: 'Photos', roots: [{ volumeId: 1, fsUuid: 'u', relRoot: 'pics', path: '/mnt/a/pics' }],
  includes: [], excludes: ['*.tmp'], cron: '0 2 * * *', watchEnabled: false, catchUp: false,
  skipVcs: true, respectIgnoreFiles: true,
  encryptionMode: 'SseS3', destPrefix: 'photos', lastJob: null, nextRunUtc: null,
};
const settings = {
  awsProfile: 'p', awsRegion: 'eu-west-1', bucket: 'my-bucket', bandwidthLimitBytesPerSecond: 0,
  telegramChatId: '42', telegramBotTokenSet: true, snsTopicArn: null, successAlerts: false,
};
const expected = {
  versioningEnabled: true, standardIaTransitionDays: 30, noncurrentVersionsToKeep: 3,
  abortIncompleteMultipartDays: 7, expiredDeleteMarkersRemoved: true, blockAllPublicAccess: true,
};

function setup(route: string) {
  const calls: { method: string; url: string; body?: any }[] = [];
  const fetchImpl = async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const body = init?.body ? JSON.parse(init.body as string) : undefined;
    calls.push({ method, url, body });
    if (url === '/api/auth/status') return json(200, { setupRequired: false, authenticated: true, csrfToken: 't' });
    if (url === '/api/rules' && method === 'GET') return json(200, [rule]);
    if (url === '/api/rules/3/dry-run')
      return json(200, { uploads: [{ contentHash: 'h', sourcePath: '/mnt/a/pics/x.jpg' }], referenceOnly: [], markForDeletion: [], clearMarks: [], deletes: [], manifestEntries: 1, safetyStop: null });
    if (url === '/api/bucket/status')
      return json(200, {
        configured: true, bucket: 'my-bucket', expected, live: { ...expected, versioningEnabled: false },
        differences: [{ setting: 'VersioningEnabled', expected: 'True', actual: 'False' }],
      });
    if (url === '/api/bucket/apply-lifecycle') return json(200, { differences: [] });
    if (url === '/api/restore') return json(200, { path: '/mnt/a/out.bin' });
    if (url === '/api/settings' && method === 'GET') return json(200, settings);
    if (url === '/api/settings' && method === 'PUT') return json(200, settings);
    if (url === '/api/notifications/test') return json(200, { status: 'Sent', providers: [{ provider: 'Telegram', outcome: 'Sent', error: null }] });
    return json(204);
  };
  render(
    <MemoryRouter initialEntries={[route]}>
      <App api={new ApiClient({ fetchImpl })} createConnection={() => hub} />
    </MemoryRouter>,
  );
  return calls;
}

describe('admin pages', () => {
  it('previews a dry run for a rule', async () => {
    const calls = setup('/rules');
    // First render of the app under parallel load can exceed the default 1s findBy timeout.
    await userEvent.click(await screen.findByRole('button', { name: 'Dry run Photos' }, { timeout: 10000 }));
    expect(await screen.findByText('1 to upload', undefined, { timeout: 5000 })).toBeInTheDocument();
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/rules/3/dry-run')).toBe(true);
  }, 20000);

  it('creates a rule from the form', async () => {
    const calls = setup('/rules');
    await userEvent.click(await screen.findByRole('button', { name: 'New rule' }));
    await userEvent.type(screen.getByLabelText('Name'), 'Docs');
    await userEvent.type(screen.getByLabelText(/Sources/), '/mnt/a/docs');
    await userEvent.click(screen.getByRole('button', { name: 'Save rule' }));
    await waitFor(() => expect(calls.find((c) => c.method === 'POST' && c.url === '/api/rules')?.body).toMatchObject({
      name: 'Docs', roots: ['/mnt/a/docs'], cron: null, encryptionMode: 'SseS3',
      skipVcs: true, respectIgnoreFiles: true,
    }));
  });

  it('shows both scan switches on by default without the warning note', async () => {
    setup('/rules');
    await userEvent.click(await screen.findByRole('button', { name: 'New rule' }));
    expect(screen.getByRole('switch', { name: 'Skip .git and other VCS folders' })).toBeChecked();
    expect(screen.getByRole('switch', { name: 'Respect .gitignore, .ignore, and .dockerignore' })).toBeChecked();
    expect(screen.queryByText('Files matched by ignore files will be backed up.')).not.toBeInTheDocument();
  });

  it('shows the warning note and sends both settings when the toggles are off', async () => {
    const calls = setup('/rules');
    await userEvent.click(await screen.findByRole('button', { name: 'New rule' }));
    await userEvent.type(screen.getByLabelText('Name'), 'Docs');
    await userEvent.type(screen.getByLabelText(/Sources/), '/mnt/a/docs');
    await userEvent.click(screen.getByRole('switch', { name: 'Skip .git and other VCS folders' }));
    await userEvent.click(screen.getByRole('switch', { name: 'Respect .gitignore, .ignore, and .dockerignore' }));
    expect(screen.getByText('Files matched by ignore files will be backed up.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Save rule' }));
    await waitFor(() => expect(calls.find((c) => c.method === 'POST' && c.url === '/api/rules')?.body).toMatchObject({
      skipVcs: false, respectIgnoreFiles: false,
    }));
  });

  it('shows bucket differences and applies the configuration', async () => {
    const calls = setup('/bucket');
    expect(await screen.findByText('Differs')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Apply expected configuration' }));
    await waitFor(() => expect(calls.some((c) => c.url === '/api/bucket/apply-lifecycle')).toBe(true));
  });

  it('restores with a master key and clears the field', async () => {
    const calls = setup('/restore');
    await userEvent.type(await screen.findByLabelText('Object key'), 'a/b');
    await userEvent.type(screen.getByLabelText(/Destination path/), '/mnt/a/out.bin');
    await userEvent.type(screen.getByLabelText(/Master key/), 'secret');
    await userEvent.click(screen.getByRole('button', { name: 'Restore' }));
    expect(await screen.findByText('Restored to /mnt/a/out.bin')).toBeInTheDocument();
    expect(calls.find((c) => c.url === '/api/restore')?.body).toEqual({ objectKey: 'a/b', outputPath: '/mnt/a/out.bin', encrypted: true, masterKey: 'secret' });
    expect(screen.getByLabelText(/Master key/)).toHaveValue('');
  });

  it('keeps secrets write-only on the settings page and sends the test request', async () => {
    const calls = setup('/settings');
    expect(await screen.findByLabelText('Telegram bot token')).toHaveValue('');
    await userEvent.click(screen.getByRole('button', { name: 'Save settings' }));
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    expect(calls.find((c) => c.method === 'PUT')?.body).not.toHaveProperty('telegramBotToken');
    await userEvent.click(screen.getByRole('button', { name: 'Send test notification' }));
    expect(await screen.findByText('Telegram: Sent')).toBeInTheDocument();
  });
});
