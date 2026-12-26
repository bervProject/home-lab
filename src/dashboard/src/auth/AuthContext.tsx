import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { api as defaultApi, type ApiClient } from '../api/client';

export type AuthPhase = 'loading' | 'setup' | 'login' | 'authenticated' | 'error';

interface AuthValue {
  phase: AuthPhase;
  api: ApiClient;
  /** Set when the initial status request failed. */
  error: string | null;
  setup(password: string): Promise<void>;
  login(password: string): Promise<void>;
  logout(): Promise<void>;
  retry(): void;
}

const AuthContext = createContext<AuthValue | null>(null);

export function AuthProvider({ api = defaultApi, children }: { api?: ApiClient; children: ReactNode }) {
  const [phase, setPhase] = useState<AuthPhase>('loading');
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    let active = true;
    setPhase('loading');
    api
      .authStatus()
      .then((s) => {
        if (active) setPhase(s.setupRequired ? 'setup' : s.authenticated ? 'authenticated' : 'login');
      })
      .catch((e: unknown) => {
        if (!active) return;
        setError(e instanceof Error ? e.message : 'Could not reach the server.');
        setPhase('error');
      });
    return () => {
      active = false;
    };
  }, [api, attempt]);

  // An expired session on any API call sends the user back to the login form.
  useEffect(() => {
    api.onUnauthorized = () => setPhase((p) => (p === 'authenticated' ? 'login' : p));
    return () => {
      api.onUnauthorized = undefined;
    };
  }, [api]);

  const setup = useCallback(async (password: string) => {
    await api.setup(password);
    setPhase('authenticated');
  }, [api]);

  const login = useCallback(async (password: string) => {
    await api.login(password);
    setPhase('authenticated');
  }, [api]);

  const logout = useCallback(async () => {
    try {
      await api.logout();
    } finally {
      // Refresh the anti-forgery token for the anonymous session used by the login form.
      setAttempt((n) => n + 1);
    }
  }, [api]);

  const retry = useCallback(() => setAttempt((n) => n + 1), []);

  const value = useMemo(
    () => ({ phase, api, error, setup, login, logout, retry }),
    [phase, api, error, setup, login, logout, retry],
  );
  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthValue {
  const ctx = useContext(AuthContext);
  if (!ctx) throw new Error('useAuth must be used inside AuthProvider');
  return ctx;
}
