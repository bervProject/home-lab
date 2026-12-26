import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { fetchRuleStatuses, type RuleStatus } from '../api/jobsApi';
import { JobActions, ProgressView } from '../components/JobWidgets';
import { useLive } from '../live/LiveContext';
import { formatBytes, formatDateTime, percent } from '../format';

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
      <h2>Overview</h2>

      <h3>Volumes</h3>
      {!loaded ? <p>Loading…</p> : volumes.length === 0 ? <p>No volumes found.</p> : (
        <table>
          <thead>
            <tr><th>Volume</th><th>Mount</th><th>Free</th><th>Total</th><th>Used</th></tr>
          </thead>
          <tbody>
            {volumes.map((v) => (
              <tr key={v.fsUuid}>
                <td>{v.label || v.fsUuid}{v.isExternal ? ' (external)' : ''}</td>
                <td>{v.mountPath}</td>
                <td>{formatBytes(v.freeBytes)}</td>
                <td>{formatBytes(v.totalBytes)}</td>
                <td>{percent(v.totalBytes - v.freeBytes, v.totalBytes) ?? 0}%</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      <h3>Running jobs</h3>
      {active.length === 0 ? <p>No jobs are running.</p> : (
        <ul>
          {active.map((j) => (
            <li key={j.id}>
              <Link to={`/jobs/${j.id}`}>Job #{j.id}</Link> {j.type} ({j.state})
              <ProgressView progress={j.progress} />
              <JobActions job={j} />
            </li>
          ))}
        </ul>
      )}

      <h3>Backup rules</h3>
      {rulesError ? <p role="alert">{rulesError}</p> : null}
      {rules.length === 0 ? <p>No backup rules yet.</p> : (
        <table>
          <thead>
            <tr><th>Rule</th><th>Last result</th><th>Finished</th><th>Next run</th></tr>
          </thead>
          <tbody>
            {rules.map((r) => (
              <tr key={r.id}>
                <td>{r.name}</td>
                <td>
                  {r.lastJob ? <Link to={`/jobs/${r.lastJob.id}`}>{r.lastJob.state}</Link> : 'Never run'}
                  {r.lastJob?.error ? ` – ${r.lastJob.error}` : ''}
                </td>
                <td>{formatDateTime(r.lastJob?.finishedAt)}</td>
                <td>{r.nextRunUtc ? formatDateTime(r.nextRunUtc) : r.cron ? '–' : 'Not scheduled'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}
