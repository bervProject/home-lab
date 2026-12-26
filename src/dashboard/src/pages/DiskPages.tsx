import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../auth/AuthContext';
import type { VolumeInfo } from '../api/types';

export interface FsEntry {
  name: string;
  path: string;
  isDirectory: boolean;
  isLink: boolean;
  size: number | null;
  modifiedUtc: string | null;
}
export interface FsListing {
  path: string | null;
  entries: FsEntry[];
  truncated: boolean;
}
export interface DuplicateSet {
  sha256: string;
  size: number;
  reclaimableBytes: number;
  files: { volumeId: number; relPath: string; path: string }[];
}
export interface DuplicatesResponse {
  sets: DuplicateSet[];
  totalReclaimableBytes: number;
  fullHashReads: number;
  warnings: string[];
}

export function formatBytes(n: number): string {
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = n;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${i === 0 ? v : v.toFixed(1)} ${units[i]}`;
}

const message = (e: unknown) => (e instanceof Error ? e.message : String(e));

export function VolumesPage() {
  const { api } = useAuth();
  const [volumes, setVolumes] = useState<VolumeInfo[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      setVolumes((await api.get<VolumeInfo[]>('/api/volumes')) ?? []);
      setError(null);
    } catch (e) {
      setError(message(e));
    }
  }, [api]);
  useEffect(() => {
    void load();
  }, [load]);

  async function mark(v: VolumeInfo) {
    try {
      const updated = await api.post<VolumeInfo>(`/api/volumes/${encodeURIComponent(v.fsUuid)}/mark-external`, {
        isExternal: !v.isExternal,
      });
      setVolumes((list) => (list ?? []).map((x) => (x.fsUuid === v.fsUuid ? (updated ?? { ...x, isExternal: !x.isExternal }) : x)));
    } catch (e) {
      setError(message(e));
    }
  }

  return (
    <section>
      <h2>Volumes</h2>
      {error && <p role="alert">{error}</p>}
      {volumes === null ? (
        !error && <p role="status">Loading…</p>
      ) : volumes.length === 0 ? (
        <p>No volumes found.</p>
      ) : (
        <table>
          <thead>
            <tr>
              <th>Label</th>
              <th>Mount path</th>
              <th>Free</th>
              <th>Total</th>
              <th>External</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {volumes.map((v) => (
              <tr key={v.fsUuid}>
                <td>{v.label || '(no label)'}</td>
                <td>{v.mountPath}</td>
                <td>{formatBytes(v.freeBytes)}</td>
                <td>{formatBytes(v.totalBytes)}</td>
                <td>{v.isExternal ? 'External' : 'Internal'}</td>
                <td>
                  <button type="button" onClick={() => mark(v)}>
                    {v.isExternal ? 'Mark internal' : 'Mark external'}
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}

export function BrowserPage() {
  const { api } = useAuth();
  const [listing, setListing] = useState<FsListing | null>(null);
  const [sizes, setSizes] = useState<Record<string, number | 'busy'>>({});
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const open = useCallback(
    async (path: string | null) => {
      try {
        const q = path ? `?path=${encodeURIComponent(path)}` : '';
        setListing((await api.get<FsListing>('/api/fs' + q)) ?? { path: null, entries: [], truncated: false });
        setError(null);
      } catch (e) {
        setError(message(e));
      }
    },
    [api],
  );
  useEffect(() => {
    void open(null);
  }, [open]);

  // Folder sizes are the sum of file sizes found by walking /api/fs.
  async function folderSize(path: string): Promise<number> {
    const l = await api.get<FsListing>('/api/fs?path=' + encodeURIComponent(path));
    let total = 0;
    for (const e of l?.entries ?? []) {
      if (e.isLink) continue;
      total += e.isDirectory ? await folderSize(e.path) : (e.size ?? 0);
    }
    return total;
  }

  async function calculate(path: string) {
    setSizes((s) => ({ ...s, [path]: 'busy' }));
    try {
      const size = await folderSize(path);
      setSizes((s) => ({ ...s, [path]: size }));
    } catch (e) {
      setSizes((s) => {
        const { [path]: _drop, ...rest } = s;
        return rest;
      });
      setError(message(e));
    }
  }

  async function scan() {
    try {
      await api.post('/api/scans', listing?.path ? { path: listing.path } : {});
      setNotice('Scan started.');
      setError(null);
    } catch (e) {
      setError(message(e));
    }
  }

  const parent = listing?.path ? parentOf(listing.path, listing.entries) : null;

  return (
    <section>
      <h2>Browser</h2>
      {error && <p role="alert">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      <p>
        Location: <code>{listing?.path ?? 'All volumes'}</code>{' '}
        {listing?.path && (
          <>
            <button type="button" onClick={() => open(parent)}>Up</button>{' '}
            <button type="button" onClick={scan}>Scan this folder</button>
          </>
        )}
      </p>
      {listing && (
        <table>
          <thead>
            <tr>
              <th>Name</th>
              <th>Size</th>
            </tr>
          </thead>
          <tbody>
            {listing.entries.map((e) => {
              const s = sizes[e.path];
              return (
                <tr key={e.path}>
                  <td>
                    {e.isDirectory && !e.isLink ? (
                      <button type="button" onClick={() => open(e.path)}>{e.name}/</button>
                    ) : (
                      e.name
                    )}
                  </td>
                  <td>
                    {!e.isDirectory ? (
                      e.size == null ? '' : formatBytes(e.size)
                    ) : e.path === listing.path || listing.path === null ? (
                      ''
                    ) : s === 'busy' ? (
                      'Calculating…'
                    ) : s !== undefined ? (
                      formatBytes(s)
                    ) : (
                      <button type="button" onClick={() => calculate(e.path)} aria-label={`Calculate size of ${e.name}`}>
                        Calculate size
                      </button>
                    )}
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
      {listing?.truncated && <p>Only the first entries are shown.</p>}
    </section>
  );
}

/** Parent folder path, or null (volume list) when already at a volume root. */
function parentOf(path: string, _entries: FsEntry[]): string | null {
  const trimmed = path.replace(/[\\/]+$/, '');
  const idx = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  if (idx <= 0 || /^[A-Za-z]:$/.test(trimmed.slice(0, idx))) return null;
  return trimmed.slice(0, idx);
}

export function DuplicatesPage() {
  const { api } = useAuth();
  const [result, setResult] = useState<DuplicatesResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const load = useCallback(async () => {
    setBusy(true);
    try {
      setResult(await api.get<DuplicatesResponse>('/api/duplicates'));
      setError(null);
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy(false);
    }
  }, [api]);

  async function startScan() {
    try {
      await api.post('/api/scans', {});
      setNotice('Scan started. Refresh the results when it finishes.');
      setError(null);
    } catch (e) {
      setError(message(e));
    }
  }

  return (
    <section>
      <h2>Duplicates</h2>
      <p>
        <button type="button" onClick={startScan}>Start scan</button>{' '}
        <button type="button" onClick={load} disabled={busy}>
          {busy ? 'Analyzing…' : 'Find duplicates'}
        </button>
      </p>
      {error && <p role="alert">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      {result && (
        <>
          <p>
            {result.sets.length} duplicate set(s). Reclaimable: <strong>{formatBytes(result.totalReclaimableBytes)}</strong>
          </p>
          {result.warnings?.length > 0 && (
            <ul aria-label="Warnings">
              {result.warnings.map((w) => (
                <li key={w}>{w}</li>
              ))}
            </ul>
          )}
          {result.sets.map((s) => (
            <article key={s.sha256}>
              <h3>
                {formatBytes(s.size)} × {s.files.length} files, {formatBytes(s.reclaimableBytes)} reclaimable
              </h3>
              <ul>
                {s.files.map((f) => (
                  <li key={f.path}>{f.path}</li>
                ))}
              </ul>
            </article>
          ))}
        </>
      )}
    </section>
  );
}
