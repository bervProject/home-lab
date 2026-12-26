// Shapes mirror src/BackupManager.Host (Security/AuthenticationExtensions.cs, Hubs/JobsHub.cs).

export interface AuthStatus {
  setupRequired: boolean;
  authenticated: boolean;
  csrfToken: string;
}

export const JOB_STATES = ['Queued', 'Running', 'Paused', 'Succeeded', 'Failed', 'Cancelled'] as const;
export type JobState = (typeof JOB_STATES)[number];

export const JOB_TYPES = ['Scan', 'Duplicates', 'Backup', 'Restore'] as const;
export type JobType = (typeof JOB_TYPES)[number];

export const LOG_LEVELS = ['Debug', 'Information', 'Warning', 'Error'] as const;
export type LogLevel = (typeof LOG_LEVELS)[number];

export interface JobProgress {
  bytesDone: number;
  bytesTotal: number | null;
  filesDone: number;
  filesTotal: number | null;
  currentFile: string | null;
  bytesPerSecond: number;
  /** .NET TimeSpan text such as "00:01:30", or null. */
  eta: string | null;
}

export interface JobSummary {
  id: number;
  type: JobType;
  ruleId: number | null;
  state: JobState;
  attempt: number;
  progress: JobProgress | null;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  error: string | null;
}

export interface VolumeInfo {
  fsUuid: string;
  label: string;
  mountPath: string;
  isExternal: boolean;
  totalBytes: number;
  freeBytes: number;
}

export interface JobsSnapshot {
  jobs: JobSummary[];
  volumes: VolumeInfo[];
}

export interface JobUpdatedEvent {
  jobId: number;
  at: string;
  state: JobState;
  error: string | null;
}

export interface JobProgressEvent {
  jobId: number;
  at: string;
  progress: JobProgress;
}

export interface LogAppendedEvent {
  jobId: number;
  at: string;
  level: LogLevel;
  message: string;
}

/** Error body returned by the API: { error, field? }. */
export interface ApiErrorBody {
  error?: string;
  field?: string | null;
  retryAfterSeconds?: number;
}
