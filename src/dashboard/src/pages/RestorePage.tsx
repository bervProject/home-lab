import { useState, type FormEvent } from 'react';
import type { RestoreRequest } from '../api/adminTypes';
import { useAuth } from '../auth/AuthContext';
import { useAction } from './useAction';

export function RestorePage() {
  const { api } = useAuth();
  const [objectKey, setObjectKey] = useState('');
  const [outputPath, setOutputPath] = useState('');
  const [encrypted, setEncrypted] = useState(true);
  const [masterKey, setMasterKey] = useState('');
  const [restoredTo, setRestoredTo] = useState<string | null>(null);
  const action = useAction();

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setRestoredTo(null);
    const body: RestoreRequest = { objectKey: objectKey.trim(), outputPath: outputPath.trim(), encrypted };
    if (encrypted && masterKey.trim() !== '') body.masterKey = masterKey.trim();
    const result = await action.run(() => api.post<{ path: string }>('/api/restore', body));
    // The key is write-only: never keep it after the request.
    setMasterKey('');
    if (result) setRestoredTo(result.path);
  };

  return (
    <section>
      <h2>Restore</h2>
      <form onSubmit={onSubmit} aria-label="Restore form">
        <label>Object key <input value={objectKey} onChange={(e) => setObjectKey(e.target.value)} required /></label>
        <label>Destination path (new file inside a known volume)
          <input value={outputPath} onChange={(e) => setOutputPath(e.target.value)} required />
        </label>
        <label>
          <input type="checkbox" checked={encrypted} onChange={(e) => setEncrypted(e.target.checked)} /> Object is client-side encrypted
        </label>
        {encrypted && (
          <label>Master key (leave empty to use the stored key)
            <input type="password" autoComplete="off" value={masterKey} onChange={(e) => setMasterKey(e.target.value)} />
          </label>
        )}
        <button type="submit" disabled={action.busy}>Restore</button>
      </form>
      {action.error && <p role="alert">{action.error}</p>}
      {restoredTo && <p role="status">Restored to {restoredTo}</p>}
    </section>
  );
}
