import {
  JOB_STATES,
  JOB_TYPES,
  LOG_LEVELS,
  type JobProgressEvent,
  type JobsSnapshot,
  type JobSummary,
  type JobUpdatedEvent,
  type LogAppendedEvent,
  type VolumeInfo,
} from './types';

export interface LiveLogEntry extends LogAppendedEvent {
  key: number;
}

export interface LiveState {
  jobs: JobSummary[];
  volumes: VolumeInfo[];
  /** Recent log lines pushed over the hub, newest last, per job. */
  logs: Record<number, LiveLogEntry[]>;
  /** True once a Snapshot has been received on the current connection. */
  loaded: boolean;
}

export const MAX_LOG_LINES_PER_JOB = 500;

export const emptyLiveState: LiveState = { jobs: [], volumes: [], logs: {}, loaded: false };

/** The hub's JSON protocol sends enums as numbers; accept either numbers or names. */
function enumName<T extends string>(names: readonly T[], value: unknown): T {
  if (typeof value === 'number') return names[value] ?? names[0];
  if (typeof value === 'string') {
    const found = names.find((n) => n.toLowerCase() === value.toLowerCase());
    if (found) return found;
  }
  return names[0];
}

export const normalizeState = (v: unknown) => enumName(JOB_STATES, v);
export const normalizeType = (v: unknown) => enumName(JOB_TYPES, v);
export const normalizeLevel = (v: unknown) => enumName(LOG_LEVELS, v);

export function normalizeJob(job: JobSummary): JobSummary {
  return { ...job, state: normalizeState(job.state), type: normalizeType(job.type) };
}

/** Replaces all state from a Snapshot. Logs are kept so a reconnect does not blank the screen. */
export function applySnapshot(prev: LiveState, snapshot: JobsSnapshot): LiveState {
  return {
    ...prev,
    jobs: [...(snapshot.jobs ?? [])].map(normalizeJob).sort((a, b) => b.id - a.id),
    volumes: snapshot.volumes ?? [],
    loaded: true,
  };
}

function upsert(jobs: JobSummary[], id: number, update: (j: JobSummary | undefined) => JobSummary | undefined): JobSummary[] {
  const index = jobs.findIndex((j) => j.id === id);
  const next = update(index >= 0 ? jobs[index] : undefined);
  if (!next) return jobs;
  if (index >= 0) return jobs.map((j, i) => (i === index ? next : j));
  return [next, ...jobs].sort((a, b) => b.id - a.id);
}

export function applyJobUpdated(prev: LiveState, e: JobUpdatedEvent): LiveState {
  const state = normalizeState(e.state);
  const jobs = upsert(prev.jobs, e.jobId, (j) =>
    j
      ? { ...j, state, error: e.error ?? null, finishedAt: isFinished(state) ? e.at : j.finishedAt }
      : undefined,
  );
  return { ...prev, jobs };
}

export function applyJobProgress(prev: LiveState, e: JobProgressEvent): LiveState {
  const jobs = upsert(prev.jobs, e.jobId, (j) => (j ? { ...j, progress: e.progress } : undefined));
  return { ...prev, jobs };
}

let logKey = 0;

export function applyLogAppended(prev: LiveState, e: LogAppendedEvent): LiveState {
  const entry: LiveLogEntry = { ...e, level: normalizeLevel(e.level), key: ++logKey };
  const existing = prev.logs[e.jobId] ?? [];
  const lines = [...existing, entry].slice(-MAX_LOG_LINES_PER_JOB);
  return { ...prev, logs: { ...prev.logs, [e.jobId]: lines } };
}

export function applyVolumeChanged(prev: LiveState, volumes: VolumeInfo[]): LiveState {
  return { ...prev, volumes: volumes ?? [] };
}

function isFinished(state: string) {
  return state === 'Succeeded' || state === 'Failed' || state === 'Cancelled';
}
