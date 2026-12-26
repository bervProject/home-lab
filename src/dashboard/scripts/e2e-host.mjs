// Starts the real Backup Manager host for the Playwright tests.
// Builds the dashboard, publishes the host, then runs the published host with a throwaway
// database, key directory, and a source folder (all under E2E_ROOT, default <tmp>/bm-e2e).
import { spawn, spawnSync } from 'node:child_process';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const dashboard = resolve(here, '..');
const hostProject = resolve(dashboard, '..', 'BackupManager.Host', 'BackupManager.Host.csproj');
const root = resolve(process.env.E2E_ROOT ?? join(tmpdir(), 'bm-e2e'));
const port = process.env.E2E_PORT ?? '5081';

rmSync(root, { recursive: true, force: true });
for (const d of ['web', 'host', 'data', 'keys', 'source']) mkdirSync(join(root, d), { recursive: true });
writeFileSync(join(root, 'source', 'hello.txt'), 'hello backup\n');
writeFileSync(join(root, 'source', 'notes.txt'), 'second file\n');

function run(cmd, args, env = {}) {
  const r = spawnSync(cmd, args, { cwd: dashboard, stdio: 'inherit', shell: process.platform === 'win32', env: { ...process.env, ...env } });
  if (r.status !== 0) process.exit(r.status ?? 1);
}

run('npx', ['vite', 'build'], { DASHBOARD_OUT_DIR: join(root, 'web') });
run('dotnet', ['publish', `"${hostProject}"`, '-c', 'Release', '-o', `"${join(root, 'host')}"`, '--nologo', '-v', 'q']);

const host = spawn('dotnet', [join(root, 'host', 'BackupManager.Host.dll')], {
  cwd: join(root, 'host'),
  stdio: 'inherit',
  env: {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: 'Production',
    BackupManager__ListenAddress: '127.0.0.1',
    BackupManager__Port: port,
    BackupManager__DatabasePath: join(root, 'data', 'backup-manager.db'),
    BackupManager__KeyDirectory: join(root, 'keys'),
    BackupManager__DashboardDirectory: join(root, 'web'),
    Serilog__MinimumLevel__Default: 'Warning',
  },
});
const stop = () => host.kill();
process.on('SIGINT', stop);
process.on('SIGTERM', stop);
host.on('exit', (code) => process.exit(code ?? 0));

