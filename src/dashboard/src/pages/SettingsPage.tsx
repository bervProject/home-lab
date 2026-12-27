import { useCallback, useEffect, useState, type FormEvent } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Checkbox from '@mui/material/Checkbox';
import CircularProgress from '@mui/material/CircularProgress';
import FormControlLabel from '@mui/material/FormControlLabel';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { NotificationTestResult, Settings, SettingsUpdate } from '../api/adminTypes';
import { useAuth } from '../auth/AuthContext';
import { errorText, useAction } from './useAction';

interface FormState {
  awsProfile: string;
  awsRegion: string;
  bucket: string;
  bandwidth: string;
  telegramChatId: string;
  telegramBotToken: string;
  snsTopicArn: string;
  successAlerts: boolean;
}

function toForm(s: Settings): FormState {
  return {
    awsProfile: s.awsProfile ?? '',
    awsRegion: s.awsRegion ?? '',
    bucket: s.bucket ?? '',
    bandwidth: String(s.bandwidthLimitBytesPerSecond),
    telegramChatId: s.telegramChatId ?? '',
    telegramBotToken: '',
    snsTopicArn: s.snsTopicArn ?? '',
    successAlerts: s.successAlerts,
  };
}

export function SettingsPage() {
  const { api } = useAuth();
  const [settings, setSettings] = useState<Settings | null>(null);
  const [form, setForm] = useState<FormState | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  const [testResult, setTestResult] = useState<NotificationTestResult | null>(null);
  const save = useAction();
  const test = useAction();

  const load = useCallback(async () => {
    try {
      const s = await api.get<Settings | undefined>('/api/settings');
      if (!s) throw new Error('The server returned no settings.');
      setSettings(s);
      setForm(toForm(s));
      setLoadError(null);
    } catch (e) {
      setLoadError(errorText(e));
    }
  }, [api]);

  useEffect(() => {
    void load();
  }, [load]);

  if (!form || !settings) {
    return (
      <section>
        <Typography variant="h5" component="h2" gutterBottom>Settings</Typography>
        {loadError ? (
          <Alert severity="error" role="alert">{loadError}</Alert>
        ) : (
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
            <CircularProgress size={20} aria-hidden="true" />
            <Typography role="status">Loading…</Typography>
          </Stack>
        )}
      </section>
    );
  }

  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => (f ? { ...f, [key]: value } : f));

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setSaved(false);
    const bandwidth = Number(form.bandwidth);
    const body: SettingsUpdate = {
      awsProfile: form.awsProfile,
      awsRegion: form.awsRegion,
      bucket: form.bucket,
      telegramChatId: form.telegramChatId,
      snsTopicArn: form.snsTopicArn,
      successAlerts: form.successAlerts,
    };
    if (form.bandwidth.trim() !== '' && Number.isFinite(bandwidth)) body.bandwidthLimitBytesPerSecond = bandwidth;
    // Only send the token when the user typed one. An empty field leaves the stored token unchanged.
    if (form.telegramBotToken !== '') body.telegramBotToken = form.telegramBotToken;
    const result = await save.run(() => api.put<Settings>('/api/settings', body));
    if (result) {
      setSettings(result);
      setForm(toForm(result));
      setSaved(true);
    }
  };

  const clearToken = async () => {
    const result = await save.run(() => api.put<Settings>('/api/settings', { telegramBotToken: '' }));
    if (result) {
      setSettings(result);
      setForm((f) => (f ? { ...f, telegramBotToken: '' } : f));
    }
  };

  const onTest = async () => {
    setTestResult(null);
    const result = await test.run(() => api.post<NotificationTestResult>('/api/notifications/test'));
    if (result) setTestResult(result);
  };

  return (
    <section>
      <Typography variant="h5" component="h2" gutterBottom>Settings</Typography>
      <form onSubmit={onSubmit} aria-label="Settings form">
        <Stack spacing={2} sx={{ maxWidth: 560, alignItems: 'flex-start' }}>
          <Paper component="fieldset" variant="outlined" sx={{ p: 2, width: '100%', minWidth: 0 }}>
            <Typography component="legend" variant="subtitle1">AWS</Typography>
            <Stack spacing={2}>
              <TextField label="AWS profile" value={form.awsProfile} onChange={(e) => set('awsProfile', e.target.value)} fullWidth />
              <TextField label="AWS region" value={form.awsRegion} onChange={(e) => set('awsRegion', e.target.value)} fullWidth />
              <TextField label="Bucket" value={form.bucket} onChange={(e) => set('bucket', e.target.value)} fullWidth />
            </Stack>
          </Paper>
          <Paper component="fieldset" variant="outlined" sx={{ p: 2, width: '100%', minWidth: 0 }}>
            <Typography component="legend" variant="subtitle1">Bandwidth</Typography>
            <TextField
              label="Upload limit (bytes per second, 0 for unlimited)"
              type="number"
              slotProps={{ htmlInput: { min: 0 } }}
              value={form.bandwidth}
              onChange={(e) => set('bandwidth', e.target.value)}
              fullWidth
            />
          </Paper>
          <Paper component="fieldset" variant="outlined" sx={{ p: 2, width: '100%', minWidth: 0 }}>
            <Typography component="legend" variant="subtitle1">Notifications</Typography>
            <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
              <TextField label="Telegram chat ID" value={form.telegramChatId} onChange={(e) => set('telegramChatId', e.target.value)} fullWidth />
              <TextField
                label="Telegram bot token"
                type="password"
                autoComplete="off"
                value={form.telegramBotToken}
                placeholder={settings.telegramBotTokenSet ? 'Stored. Type to replace.' : 'Not set'}
                onChange={(e) => set('telegramBotToken', e.target.value)}
                slotProps={{ inputLabel: { shrink: true } }}
                fullWidth
              />
              <Typography>Bot token: {settings.telegramBotTokenSet ? 'set' : 'not set'}</Typography>
              {settings.telegramBotTokenSet && (
                <Button type="button" variant="outlined" color="error" onClick={clearToken}>Remove bot token</Button>
              )}
              <TextField label="SNS topic ARN" value={form.snsTopicArn} onChange={(e) => set('snsTopicArn', e.target.value)} fullWidth />
              <FormControlLabel
                control={<Checkbox checked={form.successAlerts} onChange={(e) => set('successAlerts', e.target.checked)} />}
                label="Also alert on success"
              />
            </Stack>
          </Paper>
          <Button type="submit" variant="contained" disabled={save.busy}>Save settings</Button>
        </Stack>
      </form>
      {save.error && <Alert severity="error" role="alert" sx={{ mt: 2 }}>{save.error}</Alert>}
      {saved && <Alert severity="success" role="status" sx={{ mt: 2 }}>Settings saved.</Alert>}

      <Typography variant="h6" component="h3" sx={{ mt: 3 }} gutterBottom>Test notification</Typography>
      <Button type="button" variant="outlined" disabled={test.busy} onClick={onTest}>Send test notification</Button>
      {test.error && <Alert severity="error" role="alert" sx={{ mt: 2 }}>{test.error}</Alert>}
      {testResult && (
        <ul aria-label="Test results">
          {testResult.providers.length === 0 && <li>No providers are configured.</li>}
          {testResult.providers.map((p) => (
            <li key={p.provider}>{p.provider}: {p.outcome}{p.error ? ` (${p.error})` : ''}</li>
          ))}
        </ul>
      )}
    </section>
  );
}
