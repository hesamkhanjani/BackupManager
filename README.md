# Backup Manager

A Blazor (.NET 10) app for scheduled backups of databases, object storage and Linux servers.
It runs on its own server (Windows or Linux) and connects to your services over the network.

## Quick install

1. Download the package for your OS from the GitHub **Releases** page (no .NET install needed):
   `backup-manager-win-x64.zip`, `backup-manager-linux-x64.tar.gz` or `backup-manager-linux-arm64.tar.gz`

2. Install it as a service:

   **Windows**: extract the zip, then in an elevated (Administrator) PowerShell:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install-service.ps1
   ```

   **Linux**:

   ```bash
   mkdir backup-manager && tar -xzf backup-manager-linux-x64.tar.gz -C backup-manager
   sudo bash backup-manager/install.sh
   ```

   **Docker**:

   ```bash
   docker compose up -d --build
   ```

3. Set the login: copy `.env.example` next to the app to `.env` and edit it (see [Username and password](#username-and-password-env)):

   ```env
   BM_USERNAME=admin
   BM_PASSWORD=change-me
   ```

4. Open `http://SERVER_IP:5080`.

To run straight from source you only need the .NET 10 SDK: `dotnet run --project src` (the browser opens automatically).

To publish a release, push a tag such as `v1.0.0`; the GitHub workflow runs the tests and attaches the packages to the release.

## Features

- Bilingual UI: English (default) and Persian (right-to-left, Shamsi dates); language switch at the top of the page
- Green and black theme with light and dark mode (follows the system by default; the button at the top switches it and remembers the choice in a cookie), plus a mobile layout
- Sign-in with username and password (cookie, 12 hours)
- Any number of services, each with its own settings and schedule
- Backup every N hours, keeping the last N copies; the oldest are deleted after each new backup
- "Back up now" button, cancel a running backup, live progress bar with percentage and time remaining
- Backups page per service: date, age, size, type, duration, SHA-256, download and delete
- Manual upload of backup files for any service (uploaded files are never deleted automatically)
- Full history of every run, including failures with the tool's full error output
- Connection test before saving a service
- Service passwords are stored encrypted (ASP.NET Data Protection)

### Supported services

| Service | Method | Output | Needed on the Backup Manager server |
|---|---|---|---|
| PostgreSQL | `pg_dumpall`: all databases, roles and tablespaces | `.sql.gz` | Bundled (see below) |
| MySQL | `mysqldump --all-databases --single-transaction` | `.sql.gz` | `mysqldump` (`mysql-client` package) |
| MariaDB | `mariadb-dump --all-databases --single-transaction` | `.sql.gz` | `mariadb-dump` (`mariadb-client` package) |
| SQL Server | `BACKUP DATABASE … WITH COPY_ONLY` for each database, then the `.bak` file is read over the SQL connection | `.tar.gz` with `<db>.bak` | Nothing (built-in driver) |
| Oracle | Data Pump export (`DBMS_DATAPUMP`), full or for chosen schemas, then the dump file is read over the SQL connection | `.tar.gz` with `.dmp` and `.log` | Nothing (built-in driver) |
| MongoDB | `mongodump --archive --gzip` | `.archive.gz` | `mongodump` (MongoDB Database Tools) |
| Redis | RDB snapshot over the replication protocol (`SYNC`) | `.rdb.gz` | Nothing |
| MinIO / S3 | Every object in every bucket via the S3 API | `.tar.gz` laid out as `bucket/key` | Nothing |
| Linux | File system snapshot with `tar` over SSH (password or private key) | `.tar.gz` | Nothing (the target needs `tar`; GNU and BusyBox both work) |

Notes:

- **SQL Server**: the user must be `sysadmin`. The `.bak` file is written briefly to SQL Server's own backup folder (the instance default, or the folder you enter in the form), copied here with `OPENROWSET(BULK …)`, then deleted.
- **Oracle**: the user needs the `DATAPUMP_EXP_FULL_DATABASE` role and read/write access to the directory object (default `DATA_PUMP_DIR`).
- **Redis**: with ACLs, the user must be allowed to run `SYNC`.
- **Linux**:
  - Sign in with a password or a private key (OpenSSH or PEM, RSA or ed25519; keys with a passphrase are not supported).
  - If the user is not `root`, `sudo -n` is used when passwordless sudo is available; otherwise only the files that user can read are saved, and the result says how many were skipped.
  - Paths must be absolute and are separated by commas or new lines (spaces inside a path are fine). An empty field means all of `/` except `/proc`, `/sys`, `/dev`, `/run`, `/tmp`, `/mnt` and `/media`. Paths that don't exist are reported; if none exist, the backup fails.
  - The archive is compressed on the Backup Manager server, not on the source server, which only runs `tar`. Owners, permissions, symlinks and (with GNU tar) ACLs and extended attributes are kept.
- **MySQL / MariaDB / MongoDB**: the tool is looked up in PATH and the usual install folders (for example `C:\Program Files\MySQL\…\bin` or `/usr/bin`); you can also enter its path in the service form. The password is passed to the tool through a temporary file with restricted permissions, so it never shows on the command line.

Progress for MinIO, Redis and SQL Server/Oracle (during the copy) is exact. For dump tools, the data size is measured in parallel and scaled by the ratio from the previous backup, so it gets more accurate from the second backup on.

## Operating systems

The app runs on both **Windows** and **Linux**. The packages are self-contained, so the target server doesn't need .NET.

| | Windows | Linux |
|---|---|---|
| Package | `backup-manager-win-x64.zip` | `backup-manager-linux-x64.tar.gz` (ARM: `linux-arm64`) |
| Runs as | Windows Service via `install-service.ps1` | systemd via `install.sh` |
| Default install folder | `C:\BackupManager` | `/opt/backup-manager` |
| `pg_dumpall` | Bundled (PostgreSQL 18.6 from EDB) | Bundled (PostgreSQL 18.6 from conda-forge, glibc ≥ 2.17) |
| Installed version lookup | PATH, then `C:\Program Files\PostgreSQL\<ver>\bin` | PATH, then `/usr/lib/postgresql/<ver>/bin` and `/usr/pgsql-<ver>/bin` |

On Linux the app needs the ICU library (`libicu`), which Ubuntu, Debian and RHEL-based systems normally have.

### Bundled PostgreSQL tools

Each package contains `tools/postgresql-<version>-<rid>.tar.gz` with `pg_dumpall`, `pg_dump`, `psql` and the libraries they need. On startup the app:

1. Finds the `pg_dumpall` installed on the system and reads its version with `--version`.
2. If the installed version is the same as or newer than the bundled one, uses it.
3. Otherwise (not installed, or older), extracts the bundle once to `data/tools/postgresql-<version>`, checks that it runs, and uses it. Later starts only extract it again when the bundle has changed.

Before every backup and connection test, the app also checks that the chosen tool still exists. If it was deleted (for example the `data/tools` folder), it is installed again from the bundle.
The bundle is copied next to the app on every build (`dotnet run`, `dotnet publish` and the publish scripts). The publish scripts stop with an error if a package would be built without it.

The result is shown in the startup log and under the "pg_dumpall path" field in the service form. If no tool is available, the dashboard shows a warning. A path entered in a service's settings always wins.

To update the tool bundles (needs Node.js 22.15 or newer; downloads are cached in `tools/pgclient/.cache`):

```bash
node tools/fetch-pgclient.mjs win-x64 linux-x64
```

The publish scripts run this script themselves if `tools/pgclient` has no bundle.

### Building the packages

On Windows:

```powershell
.\publish.ps1
```

On Linux/macOS:

```bash
./publish.sh
```

Output goes to the `dist` folder. For other platforms: `.\publish.ps1 -Runtimes linux-arm64` or `./publish.sh linux-arm64`.

### Installing on Windows

Extract the zip on the server, then run PowerShell **as Administrator**:

```powershell
powershell -ExecutionPolicy Bypass -File .\install-service.ps1
```

The script copies the app to `C:\BackupManager`, creates the `BackupManager` service (automatic start, restart after a crash), opens port 5080 in the firewall and starts the service. Options: `-InstallDir D:\BackupManager -Port 8080`.
To remove the service: `uninstall-service.ps1` (your data is kept). To run without a service, just run `BackupManager.exe`.

### Installing on Linux

```bash
mkdir backup-manager && tar -xzf backup-manager-linux-x64.tar.gz -C backup-manager
cd backup-manager
sudo bash install.sh
```

The script creates the system user `backupmgr`, copies the app to `/opt/backup-manager`, and enables and starts the `backup-manager` systemd service.
Logs: `journalctl -u backup-manager -f`. To remove the service: `sudo bash uninstall.sh`.
If you put `App:BackupPath` on another disk, give that folder to the `backupmgr` user: `sudo chown -R backupmgr: /mnt/backups`.

On upgrade (running either script again with a new version), `appsettings.json`, `.env` and the `data` folder are kept.

## Running with Docker

The image includes `pg_dumpall` 18 (works with older servers too), `mysqldump`/`mariadb-dump` and `mongodump`.

```bash
docker compose up -d --build
```

Then open `http://SERVER_IP:5080`. The app database, encryption keys and backup files are stored in the `backup-data` volume.
To keep backup files on another disk, mount that path and set `App__BackupPath` (the folder must be writable by the `app` user, UID 1654).

## Development (both OSes)

```bash
dotnet run --project src
```

Address: `http://localhost:5080`

The repository pins the .NET 10 SDK in `global.json`. You can also open `BackupManager.sln` in Visual Studio or Rider.

### Tests

```bash
dotnet test tests/BackupManager.Tests
```

The tests don't need PostgreSQL, MinIO or any other server; a SQLite database and files are created in a temporary folder and cleaned up.

## Settings (`src/appsettings.json`)

| Key | Description |
|---|---|
| `Urls` | Address and port (default `http://0.0.0.0:5080`) |
| `OpenBrowser` | Open the browser on startup when run interactively (default `true`) |
| `App:DataPath` | Folder for the database and keys (default `data`) |
| `App:BackupPath` | Folder for backup files (empty = `data/backups`) |
| `App:TimeZone` | Time zone for displayed dates (default `Asia/Tehran`) |
| `Auth:Username` | Sign-in username |
| `Auth:Password` | Plain password (if empty, `Auth:PasswordHash` is used) |
| `Auth:PasswordHash` | Password hash |

All of these can also be set with environment variables (for example `Auth__Username`).

### Username and password (`.env`)

The simplest way is a `.env` file next to the app (or in the folder it is started from); `.env.example` is a template:

| Variable | Same as |
|---|---|
| `BM_USERNAME` | `Auth:Username` |
| `BM_PASSWORD` | `Auth:Password` (plain password) |
| `BM_PASSWORD_HASH` | `Auth:PasswordHash` |
| `BM_PORT` | Port (`Urls` = `http://0.0.0.0:<port>`) |
| `BM_DATA_PATH` | `App:DataPath` |
| `BM_BACKUP_PATH` | `App:BackupPath` |
| `BM_TIMEZONE` | `App:TimeZone` |

You can also set these as ordinary system environment variables. An existing environment variable wins over the `.env` file, and `BM_*` values win over `appsettings.json`. In Docker, `docker-compose.yml` reads the `.env` file next to it.
Restart the service after a change (`Restart-Service BackupManager`, `sudo systemctl restart backup-manager` or `docker compose up -d`).

> `.env` is listed in `.gitignore`. On Linux, restrict its permissions: `sudo chmod 600 /opt/backup-manager/.env`.

If you don't want a plain password in the file, generate a hash, put it in `BM_PASSWORD_HASH` and leave `BM_PASSWORD` empty:

```bash
# Windows (in the install folder)
.\BackupManager.exe hash-password "new-password"
# Linux
/opt/backup-manager/BackupManager hash-password "new-password"
# Docker
docker run --rm backup-manager:latest hash-password "new-password"
```

> Keep the `data/keys` folder together with the database. Without it, the saved service passwords can't be decrypted and must be entered again.

## Restore

PostgreSQL:

```bash
gunzip -c postgres-production_20261104-080028.sql.gz | psql -h HOST -U postgres -d postgres
```

MySQL / MariaDB:

```bash
gunzip -c mysql-prod_20261104-080028.sql.gz | mysql -h HOST -u root -p
```

SQL Server (extract each `.bak` file and copy it to the server):

```sql
RESTORE DATABASE [mydb] FROM DISK = N'C:\restore\mydb.bak' WITH REPLACE
```

Oracle:

```bash
tar -xzf oracle-prod_20261104-080028.tar.gz
impdp system@ORCLPDB1 directory=DATA_PUMP_DIR dumpfile=bm_20261104080028.dmp full=y
```

MongoDB:

```bash
mongorestore --uri "mongodb://user@HOST:27017/?authSource=admin" --archive=mongo-prod_20261104-080028.archive.gz --gzip
```

Redis (stop the Redis service first):

```bash
gunzip -c redis-prod_20261104-080028.rdb.gz > /var/lib/redis/dump.rdb
```

Linux:

```bash
sudo tar --acls --xattrs -xzpf linux-web_20261104-080028.tar.gz -C /restore
```

Run it as root so owners and permissions are restored. A whole-server snapshot doesn't contain `/proc`, `/sys`, `/dev`, `/run` or `/tmp`; create them on the target if you restore a full system.

MinIO:

```bash
mkdir restore && tar -xzf minio-prod_20261104-080028.tar.gz -C restore
mc alias set target http://HOST:9000 ACCESS_KEY SECRET_KEY
# each top-level folder is one bucket
for b in restore/*/; do mc mirror "$b" "target/$(basename "$b")"; done
```

## Behind a reverse proxy (nginx)

Blazor Server uses WebSockets, and large file uploads must be allowed:

```nginx
location / {
    proxy_pass http://127.0.0.1:5080;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_set_header Host $host;
    client_max_body_size 0;
    proxy_request_buffering off;
    proxy_read_timeout 1h;
}
```

## Code layout

- `src/Models/`: data model and DbContext (SQLite)
- `src/Services/BackupCommon.cs`: the `IBackupProvider` interface and shared helpers (running command-line tools, tar, progress estimates)
- `src/Services/*Provider.cs`: one file per service type
- `src/Services/ServiceTypes.cs`: per-type details (default port, file extension, description)
- `src/Services/PgTools.cs`: finds `pg_dumpall` and installs the bundled version on startup
- `src/Services/Loc.cs`: language (English/Persian), dates and UI text
- `src/Services/Options.cs`: settings and `.env` loading
- `src/Services/BackupEngine.cs`: runs backups, records results, deletes old copies
- `src/Services/BackupScheduler.cs`: scheduling (checks every 30 seconds)
- `src/Services/ApiEndpoints.cs`: download, upload, sign-out
- `src/Components/Pages/`: pages (dashboard, services, backups, upload, history, sign-in)
- `tools/fetch-pgclient.mjs`: builds the PostgreSQL tool bundles for each OS
- `deploy/windows/`, `deploy/linux/`: service install scripts
