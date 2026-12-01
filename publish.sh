#!/usr/bin/env bash
# Builds self-contained packages (no .NET runtime needed on the target server).
# Usage: ./publish.sh                 (win-x64 and linux-x64)
#        ./publish.sh linux-arm64
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
dist="$root/dist"
mkdir -p "$dist"
runtimes=("$@")
[ ${#runtimes[@]} -eq 0 ] && runtimes=(win-x64 linux-x64)

for rid in "${runtimes[@]}"; do
  out="$dist/$rid"
  rm -rf "$out"

  # PostgreSQL client tools (pg_dumpall, pg_dump, psql); the build copies them into tools/ and the app installs
  # them on startup, so a package without them is refused.
  if ! ls "$root"/tools/pgclient/postgresql-*-"$rid".tar.gz >/dev/null 2>&1; then
    command -v node >/dev/null 2>&1 || { echo "tools/pgclient has no client for $rid and Node.js is missing to fetch it" >&2; exit 1; }
    node "$root/tools/fetch-pgclient.mjs" "$rid"
  fi

  dotnet publish "$root/src/BackupManager.csproj" -c Release -r "$rid" --self-contained -o "$out"
  rm -f "$out/appsettings.Development.json" "$out"/*.pdb
  ls "$out"/tools/postgresql-*.tar.gz >/dev/null 2>&1 || { echo "the $rid package has no PostgreSQL client in tools/" >&2; exit 1; }
  if [[ "$rid" == win-* ]]; then
    cp "$root"/deploy/windows/* "$out"/
    cp "$root/.env.example" "$out/"
    (cd "$out" && rm -f "$dist/backup-manager-$rid.zip" && zip -qr "$dist/backup-manager-$rid.zip" .)
    echo "Created $dist/backup-manager-$rid.zip"
  else
    cp "$root"/deploy/linux/* "$out"/
    cp "$root/.env.example" "$out/"
    chmod +x "$out/BackupManager" "$out"/*.sh
    tar -czf "$dist/backup-manager-$rid.tar.gz" -C "$out" .
    echo "Created $dist/backup-manager-$rid.tar.gz"
  fi
done
