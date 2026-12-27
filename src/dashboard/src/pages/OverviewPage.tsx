import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Paper from '@mui/material/Paper';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableContainer from '@mui/material/TableContainer';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import Typography from '@mui/material/Typography';
import { useAuth } from '../auth/AuthContext';
import { fetchRuleStatuses, type RuleStatus } from '../api/jobsApi';
import { JobActions, ProgressView } from '../components/JobWidgets';
import { useLive } from '../live/LiveContext';
import { formatBytes, formatDateTime, percent } from '../format';

// Lets wide tables scroll horizontally on small screens instead of overflowing the page.
const scrollSx = { overflowX: 'auto' } as const;

export function OverviewPage() {
  const { api } = useAuth();
  const { jobs, volumes, loaded } = useLive();
  const [rules, setRules] = useState<RuleStatus[]>([]);
  const [rulesError, setRulesError] = useState<string | null>(null);

  // Reload rule status when a job changes state, since that changes the last result and next run.
  const jobStates = jobs.map((j) => `${j.id}:${j.state}`).join(',');
  useEffect(() => {
    const controller = new AbortController();
    fetchRuleStatuses(api, controller.signal).then(
      (r) => {
        setRules(r);
        setRulesError(null);
      },
      (e: unknown) => {
        if (!controller.signal.aborted) setRulesError(e instanceof Error ? e.message : 'Could not load rules.');
      },
    );
    return () => controller.abort();
  }, [api, jobStates]);

  const active = jobs.filter((j) => j.state === 'Running' || j.state === 'Paused');

  return (
    <section>
      <Typography variant="h5" component="h2" gutterBottom>Overview</Typography>

      <Typography variant="h6" component="h3" gutterBottom>Volumes</Typography>
      {!loaded ? <Typography>Loading…</Typography> : volumes.length === 0 ? <Typography>No volumes found.</Typography> : (
        <TableContainer component={Paper} sx={scrollSx}>
          <Table>
            <TableHead>
              <TableRow>
                <TableCell>Volume</TableCell>
                <TableCell>Mount</TableCell>
                <TableCell>Free</TableCell>
                <TableCell>Total</TableCell>
                <TableCell>Used</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {volumes.map((v) => (
                <TableRow key={v.fsUuid}>
                  <TableCell>{v.label || v.fsUuid}{v.isExternal ? ' (external)' : ''}</TableCell>
                  <TableCell>{v.mountPath}</TableCell>
                  <TableCell>{formatBytes(v.freeBytes)}</TableCell>
                  <TableCell>{formatBytes(v.totalBytes)}</TableCell>
                  <TableCell>{percent(v.totalBytes - v.freeBytes, v.totalBytes) ?? 0}%</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      <Typography variant="h6" component="h3" sx={{ mt: 3 }} gutterBottom>Running jobs</Typography>
      {active.length === 0 ? <Typography>No jobs are running.</Typography> : (
        <Box component="ul" sx={{ pl: 2 }}>
          {active.map((j) => (
            <li key={j.id}>
              <Link to={`/jobs/${j.id}`}>Job #{j.id}</Link> {j.type} ({j.state})
              <ProgressView progress={j.progress} />
              <JobActions job={j} />
            </li>
          ))}
        </Box>
      )}

      <Typography variant="h6" component="h3" sx={{ mt: 3 }} gutterBottom>Backup rules</Typography>
      {rulesError ? <Alert severity="error" role="alert" sx={{ mb: 2 }}>{rulesError}</Alert> : null}
      {rules.length === 0 ? <Typography>No backup rules yet.</Typography> : (
        <TableContainer component={Paper} sx={scrollSx}>
          <Table>
            <TableHead>
              <TableRow>
                <TableCell>Rule</TableCell>
                <TableCell>Last result</TableCell>
                <TableCell>Finished</TableCell>
                <TableCell>Next run</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {rules.map((r) => (
                <TableRow key={r.id}>
                  <TableCell>{r.name}</TableCell>
                  <TableCell>
                    {r.lastJob ? <Link to={`/jobs/${r.lastJob.id}`}>{r.lastJob.state}</Link> : 'Never run'}
                    {r.lastJob?.error ? ` – ${r.lastJob.error}` : ''}
                  </TableCell>
                  <TableCell>{formatDateTime(r.lastJob?.finishedAt)}</TableCell>
                  <TableCell>{r.nextRunUtc ? formatDateTime(r.nextRunUtc) : r.cron ? '–' : 'Not scheduled'}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableContainer>
      )}
    </section>
  );
}
