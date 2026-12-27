# Local Disk Backup Manager

A single-machine web application that inspects local disks and mounts, finds duplicate files, and backs selected folders up one way to an AWS S3 bucket. Backups run as resumable background jobs that you monitor from a web dashboard. It runs on Windows and Linux and serves one user.

The full requirements and design are in [.kiro/specs/local-disk-backup-manager](.kiro/specs/local-disk-backup-manager).

## Layout

| Path | Contents |
| --- | --- |
| `src/BackupManager.Core` | Scanning, planning, encryption, S3 upload, jobs, SQLite data access |
| `src/BackupManager.Host` | ASP.NET Core host: REST API, SignalR hub, authentication, serves the dashboard |
| `src/BackupManager.Restore` | Command-line tool that restores one object from S3 |
| `src/dashboard` | React + Vite web dashboard |
| `tests/BackupManager.Tests` | .NET tests |
| `deploy` | systemd unit and install scripts for Linux and Windows |
| `scripts/smoke-test.ps1` | Starts a published host and checks `/healthz` |

## Prerequisites

- .NET SDK 10
- Node.js 22 (for the dashboard)
- An AWS S3 bucket and credentials available through the default AWS SDK chain (environment variables, `~/.aws/credentials`, or an instance role)
- Docker, only for the S3 integration tests (MinIO)

## Run from source

1. Build the dashboard:

   ```bash
   cd src/dashboard
   npm ci
   npm run build
   ```

2. Publish and start the host (the publish step copies `src/dashboard/dist` into the host's `wwwroot`):

   ```bash
   dotnet publish src/BackupManager.Host -c Release -o publish
   cd publish
   ./BackupManager.Host        # BackupManager.Host.exe on Windows
   ```

3. Open <http://127.0.0.1:5080>. On first visit, set the password (at least 12 characters). Then configure the bucket in the dashboard.

To run both with restart-on-change, use `./scripts/dev.ps1` (options: `-Port`, `-NoWatch`) and open <http://localhost:5173>.

For dashboard development, run the host with `dotnet run --project src/BackupManager.Host` and, in `src/dashboard`, `npm run dev`. The Vite dev server on port 5173 proxies `/api` and `/hubs` to `http://127.0.0.1:5080` (override with `BACKEND_URL`).

## Configuration

Settings live in the `BackupManager` section of `appsettings.json`. Any key can also be set with an environment variable such as `BackupManager__Port=5090`.

| Key | Default | Meaning |
| --- | --- | --- |
| `ListenAddress` | `127.0.0.1` | Address to bind. Loopback by default. |
| `Port` | `5080` | Listen port |
| `LanAccessEnabled` | `false` | Allow a non-loopback address. Requires TLS. |
| `TlsCertificatePath` | none | PFX certificate used when LAN access is enabled |
| `ConcurrencyLimit` | `2` | Jobs that run at once (1 to 64) |
| `GracePeriod` | `7.00:00:00` | Delay between an object becoming unreferenced and its deletion |
| `DatabasePath` | `data/backup-manager.db` | SQLite file, relative to the working directory |
| `KeyDirectory` | none | Directory for the settings encryption keys |

Logs go to the console and to `logs/backup-manager-*.log` (14 days kept).

## Install as a service

Publish first, as above.

- Linux (systemd), as root:

  ```bash
  sudo ./deploy/install-linux.sh ./publish
  sudo ./deploy/install-linux.sh --uninstall
  ```

  The app installs to `/opt/backup-manager` and its data to `/var/lib/backup-manager`.

- Windows, from an elevated PowerShell:

  ```powershell
  .\deploy\install-windows-service.ps1 -PublishDir C:\BackupManager\app
  .\deploy\install-windows-service.ps1 -Uninstall
  ```

## Restore a file

If client-side encryption is on, restore with the CLI. The master key comes from `--key-file` or the `BACKUP_MANAGER_MASTER_KEY` environment variable, never from an argument.

```bash
dotnet run --project src/BackupManager.Restore -- restore --object <key> --out <path> [--bucket <name>] [--region <region>] [--key-file <path>]
```

The bucket can also come from `BACKUP_MANAGER_BUCKET`.

## Tests

```bash
dotnet test BackupManager.slnx
cd src/dashboard && npm test        # unit tests
cd src/dashboard && npm run test:e2e   # Playwright
```

Set `BACKUPMANAGER_SKIP_S3_INTEGRATION=1` to skip the Docker-based S3 tests.

## License

[MIT](LICENSE)
