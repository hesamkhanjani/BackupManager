#Requires -RunAsAdministrator
<#
  Installs (or upgrades) Backup Manager as a Windows service.
  Run from the extracted windows package in an elevated PowerShell:
    powershell -ExecutionPolicy Bypass -File .\install-service.ps1
#>
param(
    [string]$InstallDir = "C:\BackupManager",
    [int]$Port = 5080
)
$ErrorActionPreference = 'Stop'
$name = 'BackupManager'
$src = $PSScriptRoot

if (Get-Service $name -ErrorAction SilentlyContinue) { Stop-Service $name -Force }
New-Item -ItemType Directory -Force (Join-Path $InstallDir 'data') | Out-Null
$same = (Resolve-Path $src).Path.TrimEnd('\') -ieq (Resolve-Path $InstallDir).Path.TrimEnd('\')

# Keep the existing settings (login, paths) on upgrade.
$settings = Join-Path $InstallDir 'appsettings.json'
$saved = if ((Test-Path $settings) -and -not $same) { [IO.File]::ReadAllText($settings) } else { $null }
if (-not $same) { Copy-Item -Path (Join-Path $src '*') -Destination $InstallDir -Recurse -Force }
if ($saved) { [IO.File]::WriteAllText($settings, $saved) }

$exe = Join-Path $InstallDir 'BackupManager.exe'
if (-not (Get-Service $name -ErrorAction SilentlyContinue)) {
    New-Service -Name $name -DisplayName 'Backup Manager' `
        -Description 'Scheduled PostgreSQL / MinIO backups' `
        -BinaryPathName "`"$exe`" --urls http://0.0.0.0:$Port" `
        -StartupType Automatic | Out-Null
    # Restart automatically if the process crashes.
    sc.exe failure $name reset= 86400 actions= restart/10000/restart/10000/restart/60000 | Out-Null
}

if (-not (Get-NetFirewallRule -DisplayName 'Backup Manager' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'Backup Manager' -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow | Out-Null
}

Start-Service $name
Write-Host "Backup Manager is running: http://localhost:$Port  (folder: $InstallDir)"

$bundled = Get-ChildItem (Join-Path $InstallDir 'tools\postgresql-*.tar.gz') -ErrorAction SilentlyContinue
$pg = Get-ChildItem "$env:ProgramFiles\PostgreSQL\*\bin\pg_dumpall.exe" -ErrorAction SilentlyContinue
if (-not $bundled -and -not $pg -and -not (Get-Command pg_dumpall -ErrorAction SilentlyContinue)) {
    Write-Warning "This package has no bundled PostgreSQL client and pg_dumpall.exe is not installed. Install PostgreSQL (the 'Command Line Tools' component is enough)."
}
