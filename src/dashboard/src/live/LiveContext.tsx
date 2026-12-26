import { createContext, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { createJobsConnection, HubEvents, type ConnectionStatus, type HubLike } from '../api/hub';
import {
  applyJobProgress,
  applyJobUpdated,
  applyLogAppended,
  applySnapshot,
  applyVolumeChanged,
  emptyLiveState,
  type LiveState,
} from '../api/liveState';
import type { JobProgressEvent, JobsSnapshot, JobUpdatedEvent, LogAppendedEvent, VolumeInfo } from '../api/types';

interface LiveValue extends LiveState {
  status: ConnectionStatus;
}

const LiveContext = createContext<LiveValue | null>(null);

const START_RETRY_MS = 3000;

export function LiveProvider({
  createConnection = createJobsConnection,
  retryDelayMs = START_RETRY_MS,
  children,
}: {
  createConnection?: () => HubLike;
  retryDelayMs?: number;
  children: ReactNode;
}) {
  const [state, setState] = useState<LiveState>(emptyLiveState);
  const [status, setStatus] = useState<ConnectionStatus>('connecting');

  useEffect(() => {
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const conn = createConnection();

    conn.on(HubEvents.Snapshot, (s: JobsSnapshot) => setState((p) => applySnapshot(p, s)));
    conn.on(HubEvents.JobUpdated, (e: JobUpdatedEvent) => setState((p) => applyJobUpdated(p, e)));
    conn.on(HubEvents.JobProgress, (e: JobProgressEvent) => setState((p) => applyJobProgress(p, e)));
    conn.on(HubEvents.LogAppended, (e: LogAppendedEvent) => setState((p) => applyLogAppended(p, e)));
    conn.on(HubEvents.VolumeChanged, (v: VolumeInfo[]) => setState((p) => applyVolumeChanged(p, v)));

    const start = async () => {
      if (cancelled) return;
      setStatus('connecting');
      try {
        await conn.start(); // the server sends a Snapshot as soon as the connection is up
        if (!cancelled) setStatus('connected');
      } catch {
        if (cancelled) return;
        setStatus('disconnected');
        timer = setTimeout(start, retryDelayMs);
      }
    };

    conn.onreconnecting(() => !cancelled && setStatus('reconnecting'));
    conn.onreconnected(() => {
      if (cancelled) return;
      setStatus('connected');
      // The server also pushes a Snapshot on reconnect. Asking explicitly covers a missed push.
      conn.invoke('GetSnapshot').then(
        (s: JobsSnapshot) => !cancelled && setState((p) => applySnapshot(p, s)),
        () => undefined,
      );
    });
    // Automatic reconnect gave up (it should not with our policy) or the server closed the connection.
    conn.onclose(() => {
      if (cancelled) return;
      setStatus('disconnected');
      timer = setTimeout(start, retryDelayMs);
    });

    void start();

    return () => {
      cancelled = true;
      if (timer) clearTimeout(timer);
      void conn.stop();
    };
  }, [createConnection, retryDelayMs]);

  const value = useMemo(() => ({ ...state, status }), [state, status]);
  return <LiveContext.Provider value={value}>{children}</LiveContext.Provider>;
}

export function useLive(): LiveValue {
  const ctx = useContext(LiveContext);
  if (!ctx) throw new Error('useLive must be used inside LiveProvider');
  return ctx;
}
