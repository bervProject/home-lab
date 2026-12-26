import { useState, type FormEvent } from 'react';
import { ApiError } from '../api/client';
import { useAuth } from '../auth/AuthContext';

export const MIN_PASSWORD_LENGTH = 12;

export function LoginPage({ mode }: { mode: 'setup' | 'login' }) {
  const { setup, login } = useAuth();
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const isSetup = mode === 'setup';

  async function submit(e: FormEvent) {
    e.preventDefault();
    setError(null);
    if (isSetup) {
      if (password.length < MIN_PASSWORD_LENGTH) {
        setError(`Password must be at least ${MIN_PASSWORD_LENGTH} characters.`);
        return;
      }
      if (password !== confirm) {
        setError('Passwords do not match.');
        return;
      }
    }
    setBusy(true);
    try {
      await (isSetup ? setup(password) : login(password));
    } catch (err) {
      setError(err instanceof ApiError || err instanceof Error ? err.message : 'Sign-in failed.');
      setBusy(false);
    }
  }

  return (
    <main className="login">
      <h1>Backup Manager</h1>
      <form onSubmit={submit} aria-label={isSetup ? 'Set password' : 'Sign in'}>
        <h2>{isSetup ? 'Create a password' : 'Sign in'}</h2>
        {isSetup && <p>Choose a password of at least {MIN_PASSWORD_LENGTH} characters to protect this dashboard.</p>}
        <label>
          Password
          <input
            type="password"
            autoComplete={isSetup ? 'new-password' : 'current-password'}
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            required
          />
        </label>
        {isSetup && (
          <label>
            Confirm password
            <input
              type="password"
              autoComplete="new-password"
              value={confirm}
              onChange={(e) => setConfirm(e.target.value)}
              required
            />
          </label>
        )}
        {error && <p role="alert">{error}</p>}
        <button type="submit" disabled={busy}>
          {isSetup ? 'Set password' : 'Sign in'}
        </button>
      </form>
    </main>
  );
}
