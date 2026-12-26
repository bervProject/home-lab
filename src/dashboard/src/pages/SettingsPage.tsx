import { useCallback, useEffect, useState, type FormEvent } from 'react';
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
        <h2>Settings</h2>
        {loadError ? <p role="alert">{loadError}</p> : <p role="status">Loading…</p>}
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
      <h2>Settings</h2>
      <form onSubmit={onSubmit} aria-label="Settings form">
        <fieldset>
          <legend>AWS</legend>
          <label>AWS profile <input value={form.awsProfile} onChange={(e) => set('awsProfile', e.target.value)} /></label>
          <label>AWS region <input value={form.awsRegion} onChange={(e) => set('awsRegion', e.target.value)} /></label>
          <label>Bucket <input value={form.bucket} onChange={(e) => set('bucket', e.target.value)} /></label>
        </fieldset>
        <fieldset>
          <legend>Bandwidth</legend>
          <label>Upload limit (bytes per second, 0 for unlimited)
            <input type="number" min={0} value={form.bandwidth} onChange={(e) => set('bandwidth', e.target.value)} />
          </label>
        </fieldset>
        <fieldset>
          <legend>Notifications</legend>
          <label>Telegram chat ID <input value={form.telegramChatId} onChange={(e) => set('telegramChatId', e.target.value)} /></label>
          <label>Telegram bot token
            <input
              type="password"
              autoComplete="off"
              value={form.telegramBotToken}
              placeholder={settings.telegramBotTokenSet ? 'Stored. Type to replace.' : 'Not set'}
              onChange={(e) => set('telegramBotToken', e.target.value)}
            />
          </label>
          <p>Bot token: {settings.telegramBotTokenSet ? 'set' : 'not set'}</p>
          {settings.telegramBotTokenSet && <button type="button" onClick={clearToken}>Remove bot token</button>}
          <label>SNS topic ARN <input value={form.snsTopicArn} onChange={(e) => set('snsTopicArn', e.target.value)} /></label>
          <label><input type="checkbox" checked={form.successAlerts} onChange={(e) => set('successAlerts', e.target.checked)} /> Also alert on success</label>
        </fieldset>
        <button type="submit" disabled={save.busy}>Save settings</button>
      </form>
      {save.error && <p role="alert">{save.error}</p>}
      {saved && <p role="status">Settings saved.</p>}

      <h3>Test notification</h3>
      <button type="button" disabled={test.busy} onClick={onTest}>Send test notification</button>
      {test.error && <p role="alert">{test.error}</p>}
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
