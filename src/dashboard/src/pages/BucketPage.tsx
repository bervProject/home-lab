import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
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
import type { BucketConfiguration, BucketStatus } from '../api/adminTypes';
import { useAuth } from '../auth/AuthContext';
import { errorText, useAction } from './useAction';

const SETTINGS: { key: keyof BucketConfiguration; label: string }[] = [
  { key: 'versioningEnabled', label: 'Versioning' },
  { key: 'standardIaTransitionDays', label: 'Move to STANDARD_IA after (days)' },
  { key: 'noncurrentVersionsToKeep', label: 'Noncurrent versions kept' },
  { key: 'abortIncompleteMultipartDays', label: 'Abort incomplete multipart uploads after (days)' },
  { key: 'expiredDeleteMarkersRemoved', label: 'Expired delete markers removed' },
  { key: 'blockAllPublicAccess', label: 'Block all public access' },
];

const show = (v: unknown) => (v === null || v === undefined ? 'not set' : String(v));

export function BucketPage() {
  const { api } = useAuth();
  const [status, setStatus] = useState<BucketStatus | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const apply = useAction();

  const load = useCallback(async () => {
    try {
      setStatus((await api.get<BucketStatus | undefined>('/api/bucket/status')) ?? null);
      setLoadError(null);
    } catch (e) {
      setLoadError(errorText(e));
    }
  }, [api]);

  useEffect(() => {
    void load();
  }, [load]);

  const onApply = async () => {
    await apply.run(() => api.post<{ differences: unknown[] }>('/api/bucket/apply-lifecycle'));
    await load();
  };

  return (
    <section>
      <Typography variant="h5" component="h2" gutterBottom>Bucket</Typography>
      {loadError && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{loadError}</Alert>}
      {apply.error && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{apply.error}</Alert>}
      {status && !status.configured && (
        <Typography sx={{ mb: 2 }}>No S3 bucket is configured. Set one on the Settings page.</Typography>
      )}
      {status?.configured && (
        <Stack spacing={2} sx={{ mb: 2, alignItems: 'flex-start' }}>
          <Typography>Bucket: <strong>{status.bucket}</strong></Typography>
          <TableContainer component={Paper} sx={{ overflowX: 'auto' }}>
            <Table>
              <TableHead>
                <TableRow>
                  <TableCell>Setting</TableCell>
                  <TableCell>Expected</TableCell>
                  <TableCell>Actual</TableCell>
                  <TableCell>Status</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {SETTINGS.map(({ key, label }) => {
                  const diff = status.differences.find((d) => d.setting.toLowerCase() === key.toLowerCase());
                  return (
                    <TableRow key={key}>
                      <TableCell>{label}</TableCell>
                      <TableCell>{show(status.expected[key])}</TableCell>
                      <TableCell>{status.live ? show(status.live[key]) : 'unknown'}</TableCell>
                      <TableCell>{diff ? 'Differs' : 'OK'}</TableCell>
                    </TableRow>
                  );
                })}
              </TableBody>
            </Table>
          </TableContainer>
          {status.differences.length === 0 ? (
            <Typography>The bucket matches the expected configuration.</Typography>
          ) : (
            <>
              <Typography variant="h6" component="h3">Differences</Typography>
              <ul aria-label="Differences">
                {status.differences.map((d) => (
                  <li key={d.setting}>{d.setting}: expected {d.expected}, actual {d.actual}</li>
                ))}
              </ul>
              <Button type="button" variant="contained" disabled={apply.busy} onClick={onApply}>
                Apply expected configuration
              </Button>
            </>
          )}
        </Stack>
      )}
      <Button type="button" variant="outlined" onClick={() => void load()}>Refresh</Button>
    </section>
  );
}
