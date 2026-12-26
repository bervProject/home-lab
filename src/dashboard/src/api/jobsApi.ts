import type { ApiClient } from './client';
import { normalizeLevel, normalizeState, normalizeType } from './liveState';
import type { JobState, JobSummary, LogLevel } from './types';

// Shapes mirror src/BackupManager.Host/Api/JobEndpoints.cs and RuleEndpoints.cs. Enums may arrive as names or numbers.

export interface JobEvent {
  at: string;
  level: LogLevel;
  message: string;
}

export interface JobItemError {
  path: string | null;
  action: string | number;
  error: string | null;
}

export interface JobDetail {
  job: JobSummary & { ruleName?: string | null };
  events: JobEvent[];
  itemErrors: JobItemError[];
}

export interface RuleLastJob {
  id: number;
  state: JobState;
  finishedAt: string | null;
  error: string | null;
}

export interface RuleStatus {
  id: number;
  name: string;
  cron: string | null;
  lastJob: RuleLastJob | null;
  nextRunUtc: string | null;
}

const ITEM_ACTIONS = ['Upload', 'ReferenceOnly', 'Delete', 'Skip'];

export function itemActionName(action: string | number): string {
  return typeof action === 'number' ? (ITEM_ACTIONS[action] ?? String(action)) : action;
}

export async function fetchJobDetail(api: ApiClient, id: number, signal?: AbortSignal): Promise<JobDetail | null> {
  const d = await api.get<JobDetail | undefined>(`/api/jobs/${id}`, signal);
  if (!d?.job) return null;
  return {
    job: { ...d.job, state: normalizeState(d.job.state), type: normalizeType(d.job.type) },
    events: (d.events ?? []).map((e) => ({ ...e, level: normalizeLevel(e.level) })),
    itemErrors: d.itemErrors ?? [],
  };
}

export async function fetchRuleStatuses(api: ApiClient, signal?: AbortSignal): Promise<RuleStatus[]> {
  const rules = (await api.get<RuleStatus[] | undefined>('/api/rules', signal)) ?? [];
  return rules.map((r) => ({ ...r, lastJob: r.lastJob ? { ...r.lastJob, state: normalizeState(r.lastJob.state) } : null }));
}

export type JobAction = 'pause' | 'resume' | 'cancel' | 'retry';

/** Which actions the backend accepts in each state (JobEndpoints.cs). */
export function allowedActions(state: JobState): JobAction[] {
  switch (state) {
    case 'Running':
      return ['pause', 'cancel'];
    case 'Paused':
      return ['resume'];
    case 'Failed':
      return ['retry'];
    default:
      return [];
  }
}

export function runJobAction(api: ApiClient, id: number, action: JobAction, confirmMassDelete = false): Promise<unknown> {
  return action === 'retry'
    ? api.post(`/api/jobs/${id}/retry`, { confirmMassDelete })
    : api.post(`/api/jobs/${id}/${action}`);
}
