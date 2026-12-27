import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableContainer from '@mui/material/TableContainer';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import Typography from '@mui/material/Typography';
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

// Lets wide tables scroll horizontally on small screens instead of overflowing the page.
const scrollSx = { overflowX: 'auto' } as const;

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
      <Typography variant="h5" component="h2" gutterBottom>Volumes</Typography>
      {error && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{error}</Alert>}
      {volumes === null ? (
        !error && <Typography role="status">Loading…</Typography>
      ) : volumes.length === 0 ? (
        <Typography>No volumes found.</Typography>
      ) : (
        <TableContainer component={Paper} sx={scrollSx}>
          <Table>
            <TableHead>
              <TableRow>
                <TableCell>Label</TableCell>
                <TableCell>Mount path</TableCell>
                <TableCell>Free</TableCell>
                <TableCell>Total</TableCell>
                <TableCell>External</TableCell>
                <TableCell />
              </TableRow>
            </TableHead>
            <TableBody>
              {volumes.map((v) => (
                <TableRow key={v.fsUuid}>
                  <TableCell>{v.label || '(no label)'}</TableCell>
                  <TableCell>{v.mountPath}</TableCell>
                  <TableCell>{formatBytes(v.freeBytes)}</TableCell>
                  <TableCell>{formatBytes(v.totalBytes)}</TableCell>
                  <TableCell>{v.isExternal ? 'External' : 'Internal'}</TableCell>
                  <TableCell>
                    <Button type="button" variant="outlined" size="small" onClick={() => mark(v)}>
                      {v.isExternal ? 'Mark internal' : 'Mark external'}
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableContainer>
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
      <Typography variant="h5" component="h2" gutterBottom>Browser</Typography>
      {error && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{error}</Alert>}
      {notice && <Alert severity="success" role="status" sx={{ mb: 2 }}>{notice}</Alert>}
      <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', mb: 2 }}>
        <Typography component="span">
          Location: <code>{listing?.path ?? 'All volumes'}</code>
        </Typography>
        {listing?.path && (
          <>
            <Button type="button" variant="outlined" size="small" onClick={() => open(parent)}>Up</Button>
            <Button type="button" variant="contained" size="small" onClick={scan}>Scan this folder</Button>
          </>
        )}
      </Stack>
      {listing && (
        <TableContainer component={Paper} sx={scrollSx}>
          <Table>
            <TableHead>
              <TableRow>
                <TableCell>Name</TableCell>
                <TableCell>Size</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {listing.entries.map((e) => {
                const s = sizes[e.path];
                return (
                  <TableRow key={e.path}>
                    <TableCell>
                      {e.isDirectory && !e.isLink ? (
                        <Button type="button" size="small" onClick={() => open(e.path)}>{e.name}/</Button>
                      ) : (
                        e.name
                      )}
                    </TableCell>
                    <TableCell>
                      {!e.isDirectory ? (
                        e.size == null ? '' : formatBytes(e.size)
                      ) : e.path === listing.path || listing.path === null ? (
                        ''
                      ) : s === 'busy' ? (
                        'Calculating…'
                      ) : s !== undefined ? (
                        formatBytes(s)
                      ) : (
                        <Button
                          type="button"
                          size="small"
                          variant="outlined"
                          onClick={() => calculate(e.path)}
                          aria-label={`Calculate size of ${e.name}`}
                        >
                          Calculate size
                        </Button>
                      )}
                    </TableCell>
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}
      {listing?.truncated && <Typography sx={{ mt: 1 }}>Only the first entries are shown.</Typography>}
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
      <Typography variant="h5" component="h2" gutterBottom>Duplicates</Typography>
      <Stack direction="row" spacing={1} sx={{ mb: 2 }}>
        <Button type="button" variant="outlined" onClick={startScan}>Start scan</Button>
        <Button type="button" variant="contained" onClick={load} disabled={busy}>
          {busy ? 'Analyzing…' : 'Find duplicates'}
        </Button>
      </Stack>
      {error && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{error}</Alert>}
      {notice && <Alert severity="success" role="status" sx={{ mb: 2 }}>{notice}</Alert>}
      {result && (
        <>
          <Typography>
            {result.sets.length} duplicate set(s). Reclaimable: <strong>{formatBytes(result.totalReclaimableBytes)}</strong>
          </Typography>
          {result.warnings?.length > 0 && (
            <ul aria-label="Warnings">
              {result.warnings.map((w) => (
                <li key={w}>{w}</li>
              ))}
            </ul>
          )}
          {result.sets.map((s) => (
            <Box component="article" key={s.sha256} sx={{ mt: 2, ...scrollSx }}>
              <Typography variant="h6" component="h3">
                {formatBytes(s.size)} × {s.files.length} files, {formatBytes(s.reclaimableBytes)} reclaimable
              </Typography>
              <ul>
                {s.files.map((f) => (
                  <li key={f.path}>{f.path}</li>
                ))}
              </ul>
            </Box>
          ))}
        </>
      )}
    </section>
  );
}
