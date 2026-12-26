import { useCallback, useEffect, useState } from 'react';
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
      <h2>Bucket</h2>
      {loadError && <p role="alert">{loadError}</p>}
      {apply.error && <p role="alert">{apply.error}</p>}
      {status && !status.configured && <p>No S3 bucket is configured. Set one on the Settings page.</p>}
      {status?.configured && (
        <>
          <p>Bucket: <strong>{status.bucket}</strong></p>
          <table>
            <thead>
              <tr><th>Setting</th><th>Expected</th><th>Actual</th><th>Status</th></tr>
            </thead>
            <tbody>
              {SETTINGS.map(({ key, label }) => {
                const diff = status.differences.find((d) => d.setting.toLowerCase() === key.toLowerCase());
                return (
                  <tr key={key}>
                    <td>{label}</td>
                    <td>{show(status.expected[key])}</td>
                    <td>{status.live ? show(status.live[key]) : 'unknown'}</td>
                    <td>{diff ? 'Differs' : 'OK'}</td>
                  </tr>
                );
              })}
            </tbody>
          </table>
          {status.differences.length === 0 ? (
            <p>The bucket matches the expected configuration.</p>
          ) : (
            <>
              <h3>Differences</h3>
              <ul aria-label="Differences">
                {status.differences.map((d) => (
                  <li key={d.setting}>{d.setting}: expected {d.expected}, actual {d.actual}</li>
                ))}
              </ul>
              <button type="button" disabled={apply.busy} onClick={onApply}>Apply expected configuration</button>
            </>
          )}
        </>
      )}
      <button type="button" onClick={() => void load()}>Refresh</button>
    </section>
  );
}
