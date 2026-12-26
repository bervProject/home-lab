<#
.SYNOPSIS
  Installs, updates, or removes the Backup Manager Windows Service. Run from an elevated PowerShell.
.EXAMPLE
  dotnet publish src/BackupManager.Host -c Release -o C:\BackupManager\app
  .\install-windows-service.ps1 -PublishDir C:\BackupManager\app
  .\install-windows-service.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'BackupManager',
    [string]$PublishDir = (Join-Path $PSScriptRoot '..\publish'),
    [string]$DisplayName = 'Local Disk Backup Manager',
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

if ($Uninstall) {
    if ($existing) {
        if ($existing.Status -ne 'Stopped') { Stop-Service -Name $ServiceName -Force }
        & sc.exe delete $ServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed with exit code $LASTEXITCODE" }
        Write-Host "Service '$ServiceName' removed."
    } else {
        Write-Host "Service '$ServiceName' is not installed."
    }
    return
}

$exe = Join-Path (Resolve-Path $PublishDir) 'BackupManager.Host.exe'
if (-not (Test-Path $exe)) { throw "BackupManager.Host.exe not found in $PublishDir. Run dotnet publish first." }

if ($existing) {
    if ($existing.Status -ne 'Stopped') { Stop-Service -Name $ServiceName -Force }
    & sc.exe config $ServiceName binPath= "`"$exe`"" start= delayed-auto | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed with exit code $LASTEXITCODE" }
} else {
    # Runs as LocalSystem by default. Pass -Credential to New-Service to use a dedicated account.
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName $DisplayName `
        -Description 'Backs up local and external disks to Amazon S3.' -StartupType Automatic | Out-Null
    & sc.exe config $ServiceName start= delayed-auto | Out-Null
}

# Restart on failure: 5s, 30s, 60s; reset the failure counter after one day.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null

Start-Service -Name $ServiceName
Write-Host "Service '$ServiceName' installed and started. The dashboard listens on loopback (see BackupManager:ListenUrl)."
