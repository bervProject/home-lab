// Shapes mirror src/BackupManager.Host/Api (RuleEndpoints, StorageEndpoints, SettingsEndpoints).

export const ENCRYPTION_MODES = ['SseS3', 'SseKms', 'ClientSide'] as const;
export type EncryptionMode = (typeof ENCRYPTION_MODES)[number];

export interface RuleRoot {
  volumeId: number;
  fsUuid: string;
  relRoot: string;
  path: string | null;
}

export interface Rule {
  id: number;
  name: string;
  roots: RuleRoot[];
  includes: string[];
  excludes: string[];
  cron: string | null;
  watchEnabled: boolean;
  catchUp: boolean;
  skipVcs: boolean;
  respectIgnoreFiles: boolean;
  encryptionMode: EncryptionMode;
  destPrefix: string;
  lastJob: { id: number; state: string; finishedAt: string | null; error: string | null } | null;
  nextRunUtc: string | null;
}

export interface RuleRequest {
  name: string;
  roots: string[];
  includes: string[];
  excludes: string[];
  cron: string | null;
  watchEnabled: boolean;
  catchUp: boolean;
  skipVcs: boolean;
  respectIgnoreFiles: boolean;
  encryptionMode: EncryptionMode;
  destPrefix: string;
}

export interface DryRunResult {
  uploads: { contentHash: string; sourcePath: string }[];
  referenceOnly: { contentHash: string; paths: string[] }[];
  markForDeletion: string[];
  clearMarks: string[];
  deletes: string[];
  manifestEntries: number;
  safetyStop: { kind: string; message: string } | null;
}

export interface BucketConfiguration {
  versioningEnabled: boolean;
  standardIaTransitionDays: number | null;
  noncurrentVersionsToKeep: number | null;
  abortIncompleteMultipartDays: number | null;
  expiredDeleteMarkersRemoved: boolean;
  blockAllPublicAccess: boolean;
}

export interface BucketDifference {
  setting: string;
  expected: string;
  actual: string;
}

export interface BucketStatus {
  configured: boolean;
  bucket: string | null;
  expected: BucketConfiguration;
  live: BucketConfiguration | null;
  differences: BucketDifference[];
}

export interface RestoreRequest {
  objectKey: string;
  outputPath: string;
  encrypted: boolean;
  masterKey?: string;
}

/** Secrets are never returned: only whether one is stored. */
export interface Settings {
  awsProfile: string | null;
  awsRegion: string | null;
  bucket: string | null;
  bandwidthLimitBytesPerSecond: number;
  telegramChatId: string | null;
  telegramBotTokenSet: boolean;
  snsTopicArn: string | null;
  successAlerts: boolean;
}

export interface SettingsUpdate {
  awsProfile?: string;
  awsRegion?: string;
  bucket?: string;
  bandwidthLimitBytesPerSecond?: number;
  telegramChatId?: string;
  telegramBotToken?: string;
  snsTopicArn?: string;
  successAlerts?: boolean;
}

export interface NotificationTestResult {
  status: string;
  providers: { provider: string; outcome: string; error: string | null }[];
}
