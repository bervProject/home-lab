<#
.SYNOPSIS
  Starts the host (dotnet watch) and the Vite dev server together.
.DESCRIPTION
  Installs dashboard dependencies when missing or outdated, then runs both
  processes. Ctrl+C stops both. Open http://localhost:5173 (Vite proxies /api and /hubs).
.PARAMETER Port
  Host listen port. Vite proxies to it. Default 5080.
.PARAMETER NoWatch
  Use "dotnet run" instead of "dotnet watch" (no hot reload / restart on change).
#>
[CmdletBinding()]
param(
    [int]$Port = 5080,
    [switch]$NoWatch
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dashboard = Join-Path $root 'src/dashboard'
$hostProject = Join-Path $root 'src/BackupManager.Host'

# Install npm packages only when the lockfile is newer than the installed set.
$lock = Join-Path $dashboard 'package-lock.json'
$stamp = Join-Path $dashboard 'node_modules/.package-lock.json'
if (-not (Test-Path $stamp) -or (Get-Item $lock).LastWriteTime -gt (Get-Item $stamp).LastWriteTime) {
    Write-Host 'Installing dashboard dependencies...'
    Push-Location $dashboard
    try { npm ci; if ($LASTEXITCODE) { throw 'npm ci failed' } } finally { Pop-Location }
}

# Build the host once up front so the first watch start is fast and errors show early.
Write-Host 'Building host...'
dotnet build $hostProject --nologo -v q
if ($LASTEXITCODE) { throw 'dotnet build failed' }

$env:BackupManager__Port = $Port
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:BACKEND_URL = "http://127.0.0.1:$Port"

$dotnetArgs = if ($NoWatch) { @('run', '--no-build') } else { @('watch', 'run', '--no-hot-reload') }
$dotnetArgs += @('--project', $hostProject, '--no-launch-profile')

$procs = @()
try {
    $procs += Start-Process dotnet -ArgumentList $dotnetArgs -WorkingDirectory $root -NoNewWindow -PassThru
    $procs += Start-Process npm.cmd -ArgumentList @('run', 'dev') -WorkingDirectory $dashboard -NoNewWindow -PassThru
    Write-Host "Host: http://127.0.0.1:$Port   Dashboard: http://localhost:5173   (Ctrl+C to stop)"
    # Exit when either process ends.
    while (-not ($procs | Where-Object HasExited)) { Start-Sleep -Milliseconds 500 }
}
finally {
    foreach ($p in $procs) {
        if ($p -and -not $p.HasExited) { & taskkill /PID $p.Id /T /F 2>&1 | Out-Null }
    }
}
