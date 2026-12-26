import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection, type IRetryPolicy } from '@microsoft/signalr';

export const HUB_PATH = '/hubs/jobs';

export const HubEvents = {
  Snapshot: 'Snapshot',
  JobUpdated: 'JobUpdated',
  JobProgress: 'JobProgress',
  LogAppended: 'LogAppended',
  VolumeChanged: 'VolumeChanged',
} as const;

/** The subset of HubConnection the dashboard uses, so tests can supply a fake. */
export interface HubLike {
  readonly state: HubConnectionState | string;
  on(method: string, handler: (...args: any[]) => void): void;
  invoke(method: string, ...args: any[]): Promise<any>;
  start(): Promise<void>;
  stop(): Promise<void>;
  onreconnecting(handler: (error?: Error) => void): void;
  onreconnected(handler: (connectionId?: string) => void): void;
  onclose(handler: (error?: Error) => void): void;
}

/** Retries forever: 0, 1, 2, 5, 10 s, then every 15 s. */
export const reconnectPolicy: IRetryPolicy = {
  nextRetryDelayInMilliseconds(ctx) {
    const steps = [0, 1000, 2000, 5000, 10000];
    return ctx.previousRetryCount < steps.length ? steps[ctx.previousRetryCount] : 15000;
  },
};

export function createJobsConnection(path: string = HUB_PATH): HubConnection {
  return new HubConnectionBuilder()
    .withUrl(path)
    .withAutomaticReconnect(reconnectPolicy)
    .configureLogging(LogLevel.Warning)
    .build();
}

export type ConnectionStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected';
