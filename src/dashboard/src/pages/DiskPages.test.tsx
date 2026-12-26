import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ApiClient } from '../api/client';
import { AuthProvider } from '../auth/AuthContext';
import { BrowserPage, DuplicatesPage, formatBytes, VolumesPage } from './DiskPages';

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200 });

function renderPage(ui: React.ReactElement, routes: Record<string, (init?: RequestInit) => unknown>) {
  const calls: { url: string; init?: RequestInit }[] = [];
  const fetchImpl = async (url: string, init?: RequestInit) => {
    calls.push({ url, init });
    if (url === '/api/auth/status') return json({ setupRequired: false, authenticated: true, csrfToken: 't' });
    const h = routes[url];
    return h ? json(h(init)) : new Response(null, { status: 404 });
  };
  render(<AuthProvider api={new ApiClient({ fetchImpl })}>{ui}</AuthProvider>);
  return calls;
}

const vol = { fsUuid: 'u1', label: 'Data', mountPath: 'D:\\', isExternal: false, totalBytes: 2048, freeBytes: 1024 };

describe('disk pages', () => {
  it('formats bytes', () => {
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(1536)).toBe('1.5 KB');
  });

  it('lists volumes and marks one external', async () => {
    const calls = renderPage(<VolumesPage />, {
      '/api/volumes': () => [vol],
      '/api/volumes/u1/mark-external': () => ({ ...vol, isExternal: true }),
    });
    expect(await screen.findByText('Data')).toBeInTheDocument();
    expect(screen.getByText('1.0 KB')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Mark external' }));
    expect(await screen.findByRole('cell', { name: 'External' })).toBeInTheDocument();
    const post = calls.find((c) => c.url.endsWith('mark-external'))!;
    expect(JSON.parse(post.init!.body as string)).toEqual({ isExternal: true });
  });

  it('computes a folder size through /api/fs', async () => {
    const dir = (name: string, path: string) => ({ name, path, isDirectory: true, isLink: false, size: null });
    const file = (name: string, path: string, size: number) => ({ name, path, isDirectory: false, isLink: false, size });
    renderPage(<BrowserPage />, {
      '/api/fs': () => ({ path: null, truncated: false, entries: [dir('D', 'D:\\')] }),
      '/api/fs?path=D%3A%5C': () => ({ path: 'D:\\', truncated: false, entries: [dir('docs', 'D:\\docs'), file('a.bin', 'D:\\a.bin', 1024)] }),
      '/api/fs?path=D%3A%5Cdocs': () => ({ path: 'D:\\docs', truncated: false, entries: [file('b.bin', 'D:\\docs\\b.bin', 2048)] }),
    });
    await userEvent.click(await screen.findByRole('button', { name: 'D/' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Calculate size of docs' }));
    expect(await screen.findByText('2.0 KB')).toBeInTheDocument();
  });

  it('shows duplicate sets and reclaimable bytes', async () => {
    renderPage(<DuplicatesPage />, {
      '/api/duplicates': () => ({
        sets: [{ sha256: 'a', size: 1024, reclaimableBytes: 1024, files: [{ volumeId: 1, relPath: 'a', path: 'D:\\a' }, { volumeId: 1, relPath: 'b', path: 'D:\\b' }] }],
        totalReclaimableBytes: 1024,
        fullHashReads: 0,
        warnings: [],
      }),
    });
    await userEvent.click(screen.getByRole('button', { name: 'Find duplicates' }));
    await waitFor(() => expect(screen.getByText('D:\\a')).toBeInTheDocument());
    expect(screen.getByText('D:\\b')).toBeInTheDocument();
    expect(screen.getByText(/1 duplicate set/)).toHaveTextContent('1.0 KB');
  });
});
