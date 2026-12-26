import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { ENCRYPTION_MODES, type DryRunResult, type EncryptionMode, type Rule, type RuleRequest } from '../api/adminTypes';
import { useAuth } from '../auth/AuthContext';
import { errorText, useAction } from './useAction';

interface FormState {
  name: string;
  roots: string;
  includes: string;
  excludes: string;
  cron: string;
  watchEnabled: boolean;
  catchUp: boolean;
  encryptionMode: EncryptionMode;
  destPrefix: string;
}

const EMPTY: FormState = {
  name: '', roots: '', includes: '', excludes: '', cron: '', watchEnabled: false, catchUp: false,
  encryptionMode: 'SseS3', destPrefix: '',
};

const lines = (text: string) => text.split('\n').map((l) => l.trim()).filter((l) => l.length > 0);

export function toRequest(f: FormState): RuleRequest {
  return {
    name: f.name.trim(),
    roots: lines(f.roots),
    includes: lines(f.includes),
    excludes: lines(f.excludes),
    cron: f.cron.trim() === '' ? null : f.cron.trim(),
    watchEnabled: f.watchEnabled,
    catchUp: f.catchUp,
    encryptionMode: f.encryptionMode,
    destPrefix: f.destPrefix.trim(),
  };
}

function toForm(r: Rule): FormState {
  return {
    name: r.name,
    roots: r.roots.map((x) => x.path ?? x.relRoot).join('\n'),
    includes: r.includes.join('\n'),
    excludes: r.excludes.join('\n'),
    cron: r.cron ?? '',
    watchEnabled: r.watchEnabled,
    catchUp: r.catchUp,
    encryptionMode: r.encryptionMode,
    destPrefix: r.destPrefix,
  };
}

export function RulesPage() {
  const { api } = useAuth();
  const [rules, setRules] = useState<Rule[]>([]);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [editingId, setEditingId] = useState<number | 'new' | null>(null);
  const [form, setForm] = useState<FormState>(EMPTY);
  const [preview, setPreview] = useState<{ ruleId: number; result: DryRunResult } | null>(null);
  const save = useAction();
  const dry = useAction();

  const load = useCallback(async () => {
    try {
      setRules((await api.get<Rule[] | undefined>('/api/rules')) ?? []);
      setLoadError(null);
    } catch (e) {
      setLoadError(errorText(e));
    }
  }, [api]);

  useEffect(() => {
    void load();
  }, [load]);

  const edit = (rule: Rule | null) => {
    setEditingId(rule ? rule.id : 'new');
    setForm(rule ? toForm(rule) : EMPTY);
    setPreview(null);
  };
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }));

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    const body = toRequest(form);
    const saved = await save.run(() =>
      editingId === 'new' ? api.post<Rule>('/api/rules', body) : api.put<Rule>(`/api/rules/${editingId}`, body),
    );
    if (saved) {
      setEditingId(null);
      await load();
    }
  };

  const onDryRun = async (ruleId: number) => {
    const result = await dry.run(() => api.post<DryRunResult>(`/api/rules/${ruleId}/dry-run`));
    if (result) setPreview({ ruleId, result });
  };

  const onDelete = async (rule: Rule) => {
    if (!window.confirm(`Delete rule "${rule.name}"? Objects already in S3 are kept.`)) return;
    await save.run(() => api.delete<void>(`/api/rules/${rule.id}`));
    await load();
  };

  return (
    <section>
      <h2>Rules</h2>
      {loadError && <p role="alert">{loadError}</p>}
      {save.error && <p role="alert">{save.error}</p>}
      {dry.error && <p role="alert">{dry.error}</p>}

      {editingId === null && (
        <>
          <button type="button" onClick={() => edit(null)}>New rule</button>
          <table>
            <thead>
              <tr><th>Name</th><th>Sources</th><th>Schedule</th><th>Encryption</th><th>Actions</th></tr>
            </thead>
            <tbody>
              {rules.map((r) => (
                <tr key={r.id}>
                  <td>{r.name}</td>
                  <td>{r.roots.map((x) => x.path ?? `${x.relRoot} (volume offline)`).join(', ')}</td>
                  <td>{r.cron ?? 'manual'}</td>
                  <td>{r.encryptionMode}</td>
                  <td>
                    <button type="button" onClick={() => edit(r)}>Edit {r.name}</button>{' '}
                    <button type="button" disabled={dry.busy} onClick={() => onDryRun(r.id)}>Dry run {r.name}</button>{' '}
                    <button type="button" onClick={() => onDelete(r)}>Delete {r.name}</button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          {preview && <DryRunPreview result={preview.result} name={rules.find((r) => r.id === preview.ruleId)?.name ?? ''} />}
        </>
      )}

      {editingId !== null && (
        <form onSubmit={onSubmit} aria-label="Rule form">
          <label>Name <input value={form.name} onChange={(e) => set('name', e.target.value)} required /></label>
          <label>Sources (one folder per line)
            <textarea value={form.roots} onChange={(e) => set('roots', e.target.value)} rows={3} />
          </label>
          <label>Include patterns (one per line)
            <textarea value={form.includes} onChange={(e) => set('includes', e.target.value)} rows={2} />
          </label>
          <label>Exclude patterns (one per line)
            <textarea value={form.excludes} onChange={(e) => set('excludes', e.target.value)} rows={2} />
          </label>
          <label>Schedule (cron, empty for manual only)
            <input value={form.cron} onChange={(e) => set('cron', e.target.value)} placeholder="0 2 * * *" />
          </label>
          <label><input type="checkbox" checked={form.watchEnabled} onChange={(e) => set('watchEnabled', e.target.checked)} /> Watch for changes</label>
          <label><input type="checkbox" checked={form.catchUp} onChange={(e) => set('catchUp', e.target.checked)} /> Catch up missed runs</label>
          <label>Encryption
            <select value={form.encryptionMode} onChange={(e) => set('encryptionMode', e.target.value as EncryptionMode)}>
              {ENCRYPTION_MODES.map((m) => <option key={m} value={m}>{m}</option>)}
            </select>
          </label>
          <label>Destination prefix <input value={form.destPrefix} onChange={(e) => set('destPrefix', e.target.value)} /></label>
          <button type="submit" disabled={save.busy}>Save rule</button>{' '}
          <button type="button" onClick={() => setEditingId(null)}>Cancel</button>
          {editingId !== 'new' && (
            <>
              {' '}
              <button type="button" disabled={dry.busy} onClick={() => onDryRun(editingId)}>Preview (dry run)</button>
              <p>The dry run plans the saved version of this rule. Save changes first.</p>
              {preview && preview.ruleId === editingId && <DryRunPreview result={preview.result} name={form.name} />}
            </>
          )}
        </form>
      )}
    </section>
  );
}

function DryRunPreview({ result, name }: { result: DryRunResult; name: string }) {
  return (
    <section aria-label="Dry run result">
      <h3>Dry run: {name}</h3>
      {result.safetyStop && <p role="alert">Safety stop ({result.safetyStop.kind}): {result.safetyStop.message}</p>}
      <ul>
        <li>{result.uploads.length} to upload</li>
        <li>{result.referenceOnly.length} reference only</li>
        <li>{result.markForDeletion.length} to mark for deletion</li>
        <li>{result.clearMarks.length} marks to clear</li>
        <li>{result.deletes.length} to delete</li>
        <li>{result.manifestEntries} manifest entries</li>
      </ul>
      {result.uploads.length > 0 && (
        <details>
          <summary>Files to upload</summary>
          <ul>{result.uploads.slice(0, 200).map((u) => <li key={u.contentHash + u.sourcePath}>{u.sourcePath}</li>)}</ul>
        </details>
      )}
      <p>Nothing was uploaded or changed.</p>
    </section>
  );
}
