using System.Data;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using BackupManager.Models;
using Microsoft.Data.SqlClient;

namespace BackupManager.Services;

public sealed class SqlServerBackupProvider(BackupStorage storage, ILogger<SqlServerBackupProvider> logger) : IBackupProvider
{
    public ServiceType Type => ServiceType.SqlServer;

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        progress.Report(new("Connecting to SQL Server…"));
        await using var conn = await OpenAsync(c, ct);
        var folder = await BackupFolderAsync(conn, c.Service, ct);
        var databases = await DatabasesAsync(conn, c.Service, ct);
        if (databases.Count == 0) throw new BackupException("No databases found to back up");

        var sizes = new Dictionary<string, long>();
        foreach (var db in databases) sizes[db] = await DatabaseSizeAsync(conn, db, ct);
        var total = Math.Max(1, sizes.Values.Sum());
        long done = 0, rawBytes = 0;
        var sw = Stopwatch.StartNew();
        var manifest = new List<object>();

        await using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        await using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            for (var i = 0; i < databases.Count; i++)
            {
                var db = databases[i];
                var step = $"Database {db} ({i + 1}/{databases.Count})";
                progress.Report(new($"{step}: running BACKUP DATABASE", done * 100.0 / total));
                var path = JoinServerPath(folder, $"bm_{Guid.NewGuid():n}.bak");
                try
                {
                    await ExecuteAsync(conn, $"BACKUP DATABASE {Quote(db)} TO DISK = N'{Escape(path)}' WITH COPY_ONLY, INIT, FORMAT", ct);
                    long fileBytes = 0;
                    await using (var cmd = new SqlCommand($"SELECT BulkColumn FROM OPENROWSET(BULK N'{Escape(path)}', SINGLE_BLOB) AS f", conn) { CommandTimeout = 0 })
                    await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct))
                    {
                        if (!await reader.ReadAsync(ct)) throw new BackupException($"Could not read the backup file of {db}");
                        await using var blob = reader.GetStream(0);
                        await TarFiles.AddAsync(tar, $"{db}.bak", blob, storage.TempDir, n =>
                        {
                            fileBytes += n;
                            if (sw.ElapsedMilliseconds < 500) return;
                            sw.Restart();
                            var part = sizes[db] * (0.5 + 0.5 * Math.Min(1, (double)fileBytes / Math.Max(1, sizes[db])));
                            var percent = (done + part) * 100 / total;
                            progress.Report(new($"{step}: copying {Fmt.Size(fileBytes)}", Math.Min(99, percent)));
                        }, ct);
                    }
                    rawBytes += fileBytes;
                    manifest.Add(new { database = db, file = $"{db}.bak", bytes = fileBytes });
                }
                finally
                {
                    await DeleteServerFileAsync(conn, path);
                }
                done += sizes[db];
            }

            var json = JsonSerializer.Serialize(new { createdAtUtc = DateTime.UtcNow, server = c.Host, databases = manifest },
                new JsonSerializerOptions { WriteIndented = true });
            await TarFiles.AddTextAsync(tar, "_manifest.json", json, ct);
        }

        return new BackupResult($"{databases.Count} databases, {Fmt.Size(rawBytes)} of .bak files", null, rawBytes, sizes.Values.Sum());
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        await using var conn = await OpenAsync(c, ct);
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)), CAST(SERVERPROPERTY('Edition') AS nvarchar(128))", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var version = $"{reader.GetString(1)} {reader.GetString(0)}";
        await reader.CloseAsync();
        var databases = await DatabasesAsync(conn, c.Service, ct);
        var folder = await BackupFolderAsync(conn, c.Service, ct);
        return $"Connected to SQL Server {version}, {databases.Count} databases. Server backup folder: {folder}";
    }

    private static async Task<SqlConnection> OpenAsync(ServiceConnection c, CancellationToken ct)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = $"{c.Host},{c.Service.Port}",
            UserID = c.User,
            Password = c.Password,
            InitialCatalog = "master",
            Encrypt = c.Service.UseSsl ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = 15,
            Pooling = false,
            ApplicationName = "BackupManager",
        };
        var conn = new SqlConnection(csb.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch (SqlException ex)
        {
            await conn.DisposeAsync();
            throw new BackupException($"Connection failed: {ex.Message}", ex.ToString());
        }
    }

    private static async Task<List<string>> DatabasesAsync(SqlConnection conn, BackupService s, CancellationToken ct)
    {
        var named = ListText.Split(s.Items);
        if (named.Count > 0) return named;
        var list = new List<string>();
        await using var cmd = new SqlCommand(
            "SELECT name FROM sys.databases WHERE state = 0 AND name <> 'tempdb' AND source_database_id IS NULL ORDER BY database_id", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(reader.GetString(0));
        return list;
    }

    private static async Task<long> DatabaseSizeAsync(SqlConnection conn, string db, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(
            "SELECT COALESCE(SUM(CAST(size AS bigint)), 0) * 8192 FROM sys.master_files WHERE database_id = DB_ID(@db) AND type = 0", conn);
        cmd.Parameters.AddWithValue("@db", db);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<string> BackupFolderAsync(SqlConnection conn, BackupService s, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(s.ServerFolder)) return s.ServerFolder.Trim();
        await using (var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000))", conn))
        {
            if (await cmd.ExecuteScalarAsync(ct) is string path && path.Length > 0) return path;
        }
        try
        {
            await using var cmd = new SqlCommand(
                "EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'Software\\Microsoft\\MSSQLServer\\MSSQLServer', N'BackupDirectory'", conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct) && reader.GetValue(1) is string dir && dir.Length > 0) return dir;
        }
        catch (SqlException) { }
        throw new BackupException("Could not find the server's backup folder; set it in the service settings");
    }

    private static string JoinServerPath(string folder, string file)
    {
        var separator = folder.Contains('\\') || !folder.StartsWith('/') ? '\\' : '/';
        return folder.TrimEnd('\\', '/') + separator + file;
    }

    private static async Task ExecuteAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 0 };
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex)
        {
            throw new BackupException(ex.Message, ex.ToString());
        }
    }

    private async Task DeleteServerFileAsync(SqlConnection conn, string path)
    {
        foreach (var sql in new[] { $"EXEC master.sys.xp_delete_files N'{Escape(path)}'", $"EXEC master.sys.xp_delete_file 0, N'{Escape(path)}'" })
        {
            try
            {
                await using var cmd = new SqlCommand(sql, conn);
                await cmd.ExecuteNonQueryAsync();
                return;
            }
            catch (SqlException) { }
            catch (InvalidOperationException) { }
        }
        logger.LogWarning("Could not delete the temporary backup file {Path} on the SQL Server", path);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static string Escape(string text) => text.Replace("'", "''");
}
