import { useState } from 'react';
import { useAuth } from '../auth/AuthContext';
import { allowedActions, runJobAction, type JobAction } from '../api/jobsApi';
import type { JobProgress, JobSummary } from '../api/types';
import { formatBytes, formatEta, formatRate, percent } from '../format';

export function ProgressView({ progress }: { progress: JobProgress | null }) {
  if (!progress) return <p>No progress reported yet.</p>;
  const pct = percent(progress.bytesDone, progress.bytesTotal) ?? percent(progress.filesDone, progress.filesTotal);
  return (
    <div className="progress">
      {pct !== null ? <progress max={100} value={pct} aria-label="Progress">{pct}%</progress> : null}
      <dl>
        <dt>Bytes</dt>
        <dd>
          {formatBytes(progress.bytesDone)}
          {progress.bytesTotal ? ` of ${formatBytes(progress.bytesTotal)}` : ''}
        </dd>
        <dt>Files</dt>
        <dd>
          {progress.filesDone}
          {progress.filesTotal ? ` of ${progress.filesTotal}` : ''}
        </dd>
        <dt>Current file</dt>
        <dd>{progress.currentFile || '–'}</dd>
        <dt>Rate</dt>
        <dd>{formatRate(progress.bytesPerSecond)}</dd>
        <dt>ETA</dt>
        <dd>{formatEta(progress.eta)}</dd>
      </dl>
    </div>
  );
}

const ACTION_LABEL: Record<JobAction, string> = { pause: 'Pause', resume: 'Resume', cancel: 'Cancel', retry: 'Retry' };

/** Buttons for the actions the job's current state allows. The server sends the resulting state change over the hub. */
export function JobActions({ job }: { job: JobSummary }) {
  const { api } = useAuth();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirmMassDelete, setConfirmMassDelete] = useState(false);
  const actions = allowedActions(job.state);
  if (actions.length === 0) return null;

  const run = async (action: JobAction) => {
    setBusy(true);
    setError(null);
    try {
      await runJobAction(api, job.id, action, action === 'retry' && confirmMassDelete);
      setConfirmMassDelete(false);
    } catch (e) {
      setError(e instanceof Error ? e.message : 'The action failed.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="job-actions">
      {actions.includes('retry') && job.type === 'Backup' ? (
        <label>
          <input type="checkbox" checked={confirmMassDelete} onChange={(e) => setConfirmMassDelete(e.target.checked)} />
          Confirm mass delete on retry
        </label>
      ) : null}
      {actions.map((a) => (
        <button key={a} type="button" disabled={busy} onClick={() => void run(a)}>
          {ACTION_LABEL[a]}
        </button>
      ))}
      {error ? <span role="alert">{error}</span> : null}
    </div>
  );
}
