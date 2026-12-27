import { useCallback, useEffect, useState, type FormEvent } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Checkbox from '@mui/material/Checkbox';
import FormControlLabel from '@mui/material/FormControlLabel';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Switch from '@mui/material/Switch';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableContainer from '@mui/material/TableContainer';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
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
  skipVcs: boolean;
  respectIgnoreFiles: boolean;
  encryptionMode: EncryptionMode;
  destPrefix: string;
}

const EMPTY: FormState = {
  name: '', roots: '', includes: '', excludes: '', cron: '', watchEnabled: false, catchUp: false,
  skipVcs: true, respectIgnoreFiles: true, encryptionMode: 'SseS3', destPrefix: '',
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
    skipVcs: f.skipVcs,
    respectIgnoreFiles: f.respectIgnoreFiles,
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
    skipVcs: r.skipVcs,
    respectIgnoreFiles: r.respectIgnoreFiles,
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
      <Typography variant="h5" component="h2" gutterBottom>Rules</Typography>
      {loadError && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{loadError}</Alert>}
      {save.error && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{save.error}</Alert>}
      {dry.error && <Alert severity="error" role="alert" sx={{ mb: 2 }}>{dry.error}</Alert>}

      {editingId === null && (
        <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
          <Button type="button" variant="contained" onClick={() => edit(null)}>New rule</Button>
          <TableContainer component={Paper} sx={{ overflowX: 'auto' }}>
            <Table>
              <TableHead>
                <TableRow>
                  <TableCell>Name</TableCell>
                  <TableCell>Sources</TableCell>
                  <TableCell>Schedule</TableCell>
                  <TableCell>Encryption</TableCell>
                  <TableCell>Actions</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {rules.map((r) => (
                  <TableRow key={r.id}>
                    <TableCell>{r.name}</TableCell>
                    <TableCell>{r.roots.map((x) => x.path ?? `${x.relRoot} (volume offline)`).join(', ')}</TableCell>
                    <TableCell>{r.cron ?? 'manual'}</TableCell>
                    <TableCell>{r.encryptionMode}</TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={1}>
                        <Button type="button" size="small" onClick={() => edit(r)}>Edit {r.name}</Button>
                        <Button type="button" size="small" disabled={dry.busy} onClick={() => onDryRun(r.id)}>Dry run {r.name}</Button>
                        <Button type="button" size="small" color="error" onClick={() => onDelete(r)}>Delete {r.name}</Button>
                      </Stack>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
          {preview && <DryRunPreview result={preview.result} name={rules.find((r) => r.id === preview.ruleId)?.name ?? ''} />}
        </Stack>
      )}

      {editingId !== null && (
        <form onSubmit={onSubmit} aria-label="Rule form">
          <Stack spacing={2} sx={{ maxWidth: 560, alignItems: 'flex-start' }}>
            <TextField
              label="Name"
              value={form.name}
              onChange={(e) => set('name', e.target.value)}
              slotProps={{ htmlInput: { required: true } }}
              fullWidth
            />
            <TextField
              label="Sources (one folder per line)"
              multiline
              minRows={3}
              value={form.roots}
              onChange={(e) => set('roots', e.target.value)}
              fullWidth
            />
            <TextField
              label="Include patterns (one per line)"
              multiline
              minRows={2}
              value={form.includes}
              onChange={(e) => set('includes', e.target.value)}
              fullWidth
            />
            <TextField
              label="Exclude patterns (one per line)"
              multiline
              minRows={2}
              value={form.excludes}
              onChange={(e) => set('excludes', e.target.value)}
              fullWidth
            />
            <FormControlLabel
              control={<Switch checked={form.skipVcs} onChange={(e) => set('skipVcs', e.target.checked)} />}
              label="Skip .git and other VCS folders"
            />
            <FormControlLabel
              control={<Switch checked={form.respectIgnoreFiles} onChange={(e) => set('respectIgnoreFiles', e.target.checked)} />}
              label="Respect .gitignore, .ignore, and .dockerignore"
            />
            {!form.respectIgnoreFiles && (
              <Alert severity="warning" role="status" sx={{ width: '100%' }}>
                Files matched by ignore files will be backed up.
              </Alert>
            )}
            <TextField
              label="Schedule (cron, empty for manual only)"
              value={form.cron}
              onChange={(e) => set('cron', e.target.value)}
              placeholder="0 2 * * *"
              slotProps={{ inputLabel: { shrink: true } }}
              fullWidth
            />
            <FormControlLabel
              control={<Checkbox checked={form.watchEnabled} onChange={(e) => set('watchEnabled', e.target.checked)} />}
              label="Watch for changes"
            />
            <FormControlLabel
              control={<Checkbox checked={form.catchUp} onChange={(e) => set('catchUp', e.target.checked)} />}
              label="Catch up missed runs"
            />
            <TextField
              select
              label="Encryption"
              value={form.encryptionMode}
              onChange={(e) => set('encryptionMode', e.target.value as EncryptionMode)}
              slotProps={{ select: { native: true } }}
              fullWidth
            >
              {ENCRYPTION_MODES.map((m) => <option key={m} value={m}>{m}</option>)}
            </TextField>
            <TextField label="Destination prefix" value={form.destPrefix} onChange={(e) => set('destPrefix', e.target.value)} fullWidth />
            <Stack direction="row" spacing={1}>
              <Button type="submit" variant="contained" disabled={save.busy}>Save rule</Button>
              <Button type="button" variant="outlined" onClick={() => setEditingId(null)}>Cancel</Button>
              {editingId !== 'new' && (
                <Button type="button" variant="outlined" disabled={dry.busy} onClick={() => onDryRun(editingId)}>Preview (dry run)</Button>
              )}
            </Stack>
            {editingId !== 'new' && (
              <>
                <Typography>The dry run plans the saved version of this rule. Save changes first.</Typography>
                {preview && preview.ruleId === editingId && <DryRunPreview result={preview.result} name={form.name} />}
              </>
            )}
          </Stack>
        </form>
      )}
    </section>
  );
}

function DryRunPreview({ result, name }: { result: DryRunResult; name: string }) {
  return (
    <Paper component="section" variant="outlined" aria-label="Dry run result" sx={{ p: 2, width: '100%' }}>
      <Typography variant="h6" component="h3" gutterBottom>Dry run: {name}</Typography>
      {result.safetyStop && (
        <Alert severity="warning" role="alert" sx={{ mb: 2 }}>
          Safety stop ({result.safetyStop.kind}): {result.safetyStop.message}
        </Alert>
      )}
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
      <Typography>Nothing was uploaded or changed.</Typography>
    </Paper>
  );
}
