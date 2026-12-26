import { useEffect, useMemo, useState } from 'react';
import { Link, Route, Routes, useParams } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { fetchJobDetail, itemActionName, type JobDetail } from '../api/jobsApi';
import { JobActions, ProgressView } from '../components/JobWidgets';
import { useLive } from '../live/LiveContext';
import { formatDateTime } from '../format';

export function JobsPage() {
  return (
    <section>
      <h2>Jobs</h2>
      <Routes>
        <Route index element={<JobList />} />
        <Route path=":id" element={<JobDetailView />} />
      </Routes>
    </section>
  );
}

function JobList() {
  const { jobs, loaded } = useLive();
  if (!loaded) return <p>Loading…</p>;
  if (jobs.length === 0) return <p>No jobs yet.</p>;
  return (
    <table>
      <thead>
        <tr><th>Job</th><th>Type</th><th>State</th><th>Progress</th><th>Started</th><th>Actions</th></tr>
      </thead>
      <tbody>
        {jobs.map((j) => (
          <tr key={j.id}>
            <td><Link to={`/jobs/${j.id}`}>#{j.id}</Link></td>
            <td>{j.type}</td>
            <td>{j.state}</td>
            <td>
              {j.state === 'Running' && j.progress
                ? `${j.progress.filesDone} files, ${j.progress.currentFile ?? ''}`
                : j.error ?? ''}
            </td>
            <td>{formatDateTime(j.startedAt ?? j.createdAt)}</td>
            <td><JobActions job={j} /></td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function JobDetailView() {
  const id = Number(useParams().id);
  const { api } = useAuth();
  const { jobs, logs, loaded } = useLive();
  const live = jobs.find((j) => j.id === id);
  const [detail, setDetail] = useState<JobDetail | null>(null);
  const [error, setError] = useState<string | null>(null);

  // Reload the stored log and file errors on open and whenever the job changes state.
  const state = live?.state;
  useEffect(() => {
    if (!Number.isFinite(id)) return;
    const controller = new AbortController();
    fetchJobDetail(api, id, controller.signal).then(
      (d) => {
        setDetail(d);
        setError(null);
      },
      (e: unknown) => {
        if (!controller.signal.aborted) setError(e instanceof Error ? e.message : 'Could not load the job.');
      },
    );
    return () => controller.abort();
  }, [api, id, state]);

  // Log lines pushed over the hub after the stored ones were loaded.
  const entries = useMemo(() => {
    const stored = detail?.events ?? [];
    const lastStored = stored.length > 0 ? Date.parse(stored[stored.length - 1].at) : -Infinity;
    const pushed = (logs[id] ?? []).filter((l) => !(Date.parse(l.at) <= lastStored));
    return [...stored.map((e, i) => ({ key: `s${i}`, ...e })), ...pushed.map((e) => ({ key: `l${e.key}`, at: e.at, level: e.level, message: e.message }))];
  }, [detail, logs, id]);

  const job = live ?? detail?.job;
  if (!job) {
    if (error) return <p role="alert">{error}</p>;
    return <p>{loaded && !detail ? 'Job not found.' : 'Loading…'}</p>;
  }

  return (
    <div>
      <p><Link to="/jobs">← All jobs</Link></p>
      <h3>Job #{job.id}: {job.type}</h3>
      <p>
        State: <strong>{job.state}</strong> (attempt {job.attempt})
        {detail?.job.ruleName ? <> · Rule: {detail.job.ruleName}</> : null}
      </p>
      <p>Started {formatDateTime(job.startedAt)}; finished {formatDateTime(job.finishedAt)}</p>
      {job.error ? <p role="alert">{job.error}</p> : null}
      <JobActions job={job} />
      {job.state === 'Running' || job.state === 'Paused' ? <ProgressView progress={job.progress} /> : null}

      <h4>File errors</h4>
      {(detail?.itemErrors.length ?? 0) === 0 ? <p>No file errors.</p> : (
        <ul>
          {detail!.itemErrors.map((e, i) => (
            <li key={i}>{itemActionName(e.action)} {e.path ?? '(unknown file)'}: {e.error ?? 'failed'}</li>
          ))}
        </ul>
      )}

      <h4>Log</h4>
      {entries.length === 0 ? <p>No log entries.</p> : (
        <ol className="log">
          {entries.map((e) => (
            <li key={e.key}>
              <time>{formatDateTime(e.at)}</time> [{e.level}] {e.message}
            </li>
          ))}
        </ol>
      )}
    </div>
  );
}
