<#
  Builds self-contained packages (no .NET runtime needed on the target server):
    dist\backup-manager-win-x64.zip
    dist\backup-manager-linux-x64.tar.gz
  Usage: .\publish.ps1                      (both)
         .\publish.ps1 -Runtimes linux-arm64
#>
param([string[]]$Runtimes = @('win-x64', 'linux-x64'))
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null

foreach ($rid in $Runtimes) {
    $out = Join-Path $dist $rid
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }

    # PostgreSQL client tools (pg_dumpall, pg_dump, psql); the build copies them into tools\ and the app installs
    # them on startup, so a package without them is refused.
    $pgDir = Join-Path $root 'tools\pgclient'
    if (-not (Get-ChildItem $pgDir -Filter "postgresql-*-$rid.tar.gz" -ErrorAction SilentlyContinue)) {
        if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw "tools\pgclient has no client for $rid and Node.js is missing to fetch it" }
        node (Join-Path $root 'tools\fetch-pgclient.mjs') $rid
        if ($LASTEXITCODE -ne 0) { throw "fetching the PostgreSQL client for $rid failed" }
    }

    dotnet publish (Join-Path $root 'src\BackupManager.csproj') -c Release -r $rid --self-contained -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish failed for $rid" }
    Remove-Item (Join-Path $out 'appsettings.Development.json') -ErrorAction SilentlyContinue
    Get-ChildItem $out -Filter *.pdb | Remove-Item
    if (-not (Get-ChildItem (Join-Path $out 'tools') -Filter 'postgresql-*.tar.gz' -ErrorAction SilentlyContinue)) {
        throw "the $rid package has no PostgreSQL client in tools\"
    }

    if ($rid -like 'win-*') {
        Copy-Item (Join-Path $root 'deploy\windows\*') $out
        Copy-Item (Join-Path $root '.env.example') $out
        $archive = Join-Path $dist "backup-manager-$rid.zip"
        if (Test-Path $archive) { Remove-Item $archive }
        Compress-Archive -Path (Join-Path $out '*') -DestinationPath $archive
    }
    else {
        Copy-Item (Join-Path $root 'deploy\linux\*') $out
        Copy-Item (Join-Path $root '.env.example') $out
        $archive = Join-Path $dist "backup-manager-$rid.tar.gz"
        tar -czf $archive -C $out .
        if ($LASTEXITCODE -ne 0) { throw "tar failed for $rid" }
    }
    Write-Host "Created $archive"
}
