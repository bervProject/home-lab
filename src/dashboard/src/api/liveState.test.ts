import {
  applyJobProgress,
  applyJobUpdated,
  applyLogAppended,
  applySnapshot,
  applyVolumeChanged,
  emptyLiveState,
  MAX_LOG_LINES_PER_JOB,
} from './liveState';
import type { JobProgress, JobSummary } from './types';

const job = (id: number, state: unknown = 'Running'): JobSummary =>
  ({ id, type: 'Backup', ruleId: 1, state, attempt: 1, progress: null, createdAt: '', startedAt: null, finishedAt: null, error: null }) as JobSummary;

const progress: JobProgress = { bytesDone: 5, bytesTotal: 10, filesDone: 1, filesTotal: 2, currentFile: 'a', bytesPerSecond: 1, eta: null };

describe('liveState', () => {
  it('replaces state from a snapshot and maps numeric enums to names', () => {
    const s = applySnapshot(emptyLiveState, { jobs: [job(1, 3), job(2, 1)], volumes: [] });
    expect(s.loaded).toBe(true);
    expect(s.jobs.map((j) => [j.id, j.state])).toEqual([[2, 'Running'], [1, 'Succeeded']]);
  });

  it('updates job state and progress', () => {
    let s = applySnapshot(emptyLiveState, { jobs: [job(1)], volumes: [] });
    s = applyJobProgress(s, { jobId: 1, at: 't', progress });
    s = applyJobUpdated(s, { jobId: 1, at: 'end', state: 'Failed', error: 'boom' });
    expect(s.jobs[0]).toMatchObject({ state: 'Failed', error: 'boom', finishedAt: 'end', progress });
  });

  it('ignores events for unknown jobs', () => {
    const s = applyJobUpdated(emptyLiveState, { jobId: 5, at: 't', state: 'Running', error: null });
    expect(s.jobs).toEqual([]);
  });

  it('caps log lines per job and replaces volumes', () => {
    let s = emptyLiveState;
    for (let i = 0; i < MAX_LOG_LINES_PER_JOB + 5; i++) s = applyLogAppended(s, { jobId: 1, at: 't', level: 2 as never, message: `m${i}` });
    expect(s.logs[1]).toHaveLength(MAX_LOG_LINES_PER_JOB);
    expect(s.logs[1][0].level).toBe('Warning');
    expect(applyVolumeChanged(s, []).volumes).toEqual([]);
  });
});
