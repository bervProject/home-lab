<#
.SYNOPSIS
  Smoke test: publishes (or uses) the host, starts it, and verifies /healthz and the SPA respond.
.PARAMETER PublishDir
  Directory of a published host. When omitted, the host is published to a temp directory first.
.PARAMETER Port
  Port to listen on (loopback). Default 5081 to avoid clashing with a real install.
.PARAMETER TimeoutSeconds
  How long to wait for /healthz.
Works with PowerShell 7 on Windows and Linux (Requirements 14.1, 14.2, 14.3).
#>
param(
    [string]$PublishDir,
    [int]$Port = 5081,
    [int]$TimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ("bm-smoke-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

if (-not $PublishDir) {
    $PublishDir = Join-Path $work 'publish'
    dotnet publish (Join-Path $repo 'src/BackupManager.Host/BackupManager.Host.csproj') -c Release -o $PublishDir --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
}

$dll = Join-Path $PublishDir 'BackupManager.Host.dll'
if (-not (Test-Path $dll)) { throw "Published host not found: $dll" }

$data = Join-Path $work 'data'
New-Item -ItemType Directory -Path $data | Out-Null
$env:BackupManager__Port = "$Port"
$env:BackupManager__ListenAddress = '127.0.0.1'
$env:BackupManager__DatabasePath = Join-Path $data 'backup-manager.db'
$env:BackupManager__KeyDirectory = Join-Path $data 'keys'
$env:ASPNETCORE_URLS = $null
$env:ASPNETCORE_ENVIRONMENT = 'Production'

$out = Join-Path $work 'host.out.log'
$err = Join-Path $work 'host.err.log'
$proc = Start-Process dotnet -ArgumentList "`"$dll`"" -WorkingDirectory $PublishDir `
    -RedirectStandardOutput $out -RedirectStandardError $err -PassThru -NoNewWindow
$failed = $true
try {
    $base = "http://127.0.0.1:$Port"
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $healthy = $false
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) { throw "Host exited early with code $($proc.ExitCode)" }
        try {
            $r = Invoke-WebRequest "$base/healthz" -UseBasicParsing -TimeoutSec 3
            if ($r.StatusCode -eq 200) { $healthy = $true; break }
        } catch { Start-Sleep -Milliseconds 500 }
    }
    if (-not $healthy) { throw "/healthz did not return 200 within $TimeoutSeconds s" }
    Write-Host "OK /healthz -> 200"

    # Unauthenticated API access must be rejected (Requirement 13.3), proving the pipeline is wired.
    $code = 0
    try {
        Invoke-WebRequest "$base/api/volumes" -UseBasicParsing -TimeoutSec 5 -MaximumRedirection 0 | Out-Null
        $code = 200
    } catch {
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode } else { throw }
    }
    if ($code -ne 401 -and $code -ne 403) { throw "Unexpected status $code for unauthenticated /api/volumes" }
    Write-Host "OK unauthenticated API -> $code"

    # The published output must contain the Dashboard when it was built.
    if (Test-Path (Join-Path $PublishDir 'wwwroot/index.html')) {
        $spa = Invoke-WebRequest "$base/" -UseBasicParsing -TimeoutSec 5
        if ($spa.StatusCode -ne 200 -or $spa.Content -notmatch '<div id="root"') { throw "SPA index not served" }
        Write-Host "OK SPA served"
    } else {
        Write-Host "SKIP SPA check (no wwwroot/index.html in publish output)"
    }
    $failed = $false
    Write-Host "Smoke test passed"
}
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force; $proc.WaitForExit(10000) | Out-Null }
    if ($failed) {
        Write-Host "--- host stdout ---"; if (Test-Path $out) { Get-Content $out -Tail 50 }
        Write-Host "--- host stderr ---"; if (Test-Path $err) { Get-Content $err -Tail 50 }
    }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failed) { exit 1 }
