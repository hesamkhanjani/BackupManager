using System.Data;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using BackupManager.Models;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackupManager.Services;

public sealed partial class OracleBackupProvider(BackupStorage storage, ILogger<OracleBackupProvider> logger) : IBackupProvider
{
    public ServiceType Type => ServiceType.Oracle;

    private static string Directory(BackupService s) =>
        string.IsNullOrWhiteSpace(s.ServerFolder) ? "DATA_PUMP_DIR" : s.ServerFolder.Trim().ToUpperInvariant();

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        progress.Report(new("Connecting to Oracle…"));
        await using var conn = await OpenAsync(c, ct);
        var directory = Directory(c.Service);
        var source = await MeasureAsync(conn, ct);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var job = $"BM_EXPORT_{stamp}";
        var dumpFile = $"bm_{stamp}.dmp";
        var logFile = $"bm_{stamp}.log";
        var schemas = Schemas(c.Service);

        try
        {
            progress.Report(new(schemas.Count == 0 ? "Running full Data Pump export…" : $"Exporting {schemas.Count} schemas with Data Pump…"));
            await using (var stop = ct.Register(() => _ = StopJobAsync(c, job)))
            {
                var state = await RunExportAsync(conn, job, directory, dumpFile, logFile, schemas, ct);
                ct.ThrowIfCancellationRequested();
                if (state != "COMPLETED")
                {
                    var log = await TryReadTextAsync(conn, directory, logFile, ct);
                    throw new BackupException($"Data Pump job ended with state {state}", log);
                }
            }

            long copied = 0;
            var sw = Stopwatch.StartNew();
            var exportLog = await TryReadTextAsync(conn, directory, logFile, ct) ?? "";
            await using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            await using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            {
                await using var cmd = new OracleCommand("SELECT BFILENAME(:dir, :name) FROM dual", conn) { BindByName = true };
                cmd.Parameters.Add("dir", directory);
                cmd.Parameters.Add("name", dumpFile);
                await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                await reader.ReadAsync(ct);
                using var bfile = reader.GetOracleBFile(0);
                bfile.OpenFile();
                var length = bfile.Length;
                await TarFiles.AddAsync(tar, dumpFile, bfile, storage.TempDir, n =>
                {
                    copied += n;
                    if (sw.ElapsedMilliseconds < 500) return;
                    sw.Restart();
                    progress.Report(new($"Copying dump file: {Fmt.Size(copied)} of {Fmt.Size(length)}", Math.Min(99, copied * 100.0 / Math.Max(1, length))));
                }, ct);
                await TarFiles.AddTextAsync(tar, logFile, exportLog, ct);
            }

            var scope = schemas.Count == 0 ? "Full export" : $"{schemas.Count} schemas";
            return new BackupResult($"{scope}, {Fmt.Size(copied)} dump file", exportLog.Length > 0 ? exportLog : null, copied, source);
        }
        finally
        {
            await DeleteServerFileAsync(conn, directory, dumpFile);
            await DeleteServerFileAsync(conn, directory, logFile);
        }
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        await using var conn = await OpenAsync(c, ct);
        await using var cmd = new OracleCommand("SELECT directory_path FROM all_directories WHERE directory_name = :dir", conn) { BindByName = true };
        cmd.Parameters.Add("dir", Directory(c.Service));
        var path = await cmd.ExecuteScalarAsync(ct);
        if (path is null or DBNull)
            throw new BackupException($"Connected to Oracle {conn.ServerVersion}, but directory {Directory(c.Service)} is not visible to this user");
        return $"Connected to Oracle {conn.ServerVersion}. Directory {Directory(c.Service)}: {path}";
    }

    private static async Task<OracleConnection> OpenAsync(ServiceConnection c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Service.Database))
            throw new BackupException("Enter the Oracle service name");
        var csb = new OracleConnectionStringBuilder
        {
            UserID = c.User,
            Password = c.Password,
            DataSource = $"{c.Host}:{c.Service.Port}/{c.Service.Database.Trim()}",
            ConnectionTimeout = 15,
            Pooling = false,
        };
        var conn = new OracleConnection(csb.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch (OracleException ex)
        {
            await conn.DisposeAsync();
            throw new BackupException($"Connection failed: {ex.Message}", ex.ToString());
        }
    }

    private static List<string> Schemas(BackupService s)
    {
        var names = ListText.Split(s.Items).Select(n => n.ToUpperInvariant()).ToList();
        var invalid = names.FirstOrDefault(n => !SchemaName().IsMatch(n));
        if (invalid != null) throw new BackupException($"Invalid schema name: {invalid}");
        return names;
    }

    private static async Task<string> RunExportAsync(OracleConnection conn, string job, string directory, string dumpFile, string logFile,
        List<string> schemas, CancellationToken ct)
    {
        var filter = schemas.Count == 0 ? "" :
            "DBMS_DATAPUMP.METADATA_FILTER(handle => h, name => 'SCHEMA_EXPR', value => :schemas);";
        var sql = $"""
            DECLARE
              h NUMBER;
              st VARCHAR2(30);
            BEGIN
              h := DBMS_DATAPUMP.OPEN(operation => 'EXPORT', job_mode => :mode, job_name => :job);
              DBMS_DATAPUMP.ADD_FILE(handle => h, filename => :dump, directory => :dir);
              DBMS_DATAPUMP.ADD_FILE(handle => h, filename => :log, directory => :dir, filetype => DBMS_DATAPUMP.KU$_FILE_TYPE_LOG_FILE);
              {filter}
              DBMS_DATAPUMP.START_JOB(h);
              DBMS_DATAPUMP.WAIT_FOR_JOB(h, st);
              :state := st;
            END;
            """;
        await using var cmd = new OracleCommand(sql, conn) { BindByName = true, CommandTimeout = 0 };
        cmd.Parameters.Add("mode", schemas.Count == 0 ? "FULL" : "SCHEMA");
        cmd.Parameters.Add("job", job);
        cmd.Parameters.Add("dump", dumpFile);
        cmd.Parameters.Add("dir", directory);
        cmd.Parameters.Add("log", logFile);
        if (schemas.Count > 0)
            cmd.Parameters.Add("schemas", "IN (" + string.Join(", ", schemas.Select(s => $"'{s}'")) + ")");
        var state = cmd.Parameters.Add("state", OracleDbType.Varchar2, 30, null, ParameterDirection.Output);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (OracleException ex) when (!ct.IsCancellationRequested)
        {
            throw new BackupException($"Data Pump export failed: {ex.Message}", ex.ToString());
        }
        return state.Value?.ToString() ?? "UNKNOWN";
    }

    private async Task StopJobAsync(ServiceConnection c, string job)
    {
        try
        {
            await using var conn = await OpenAsync(c, CancellationToken.None);
            await using var cmd = new OracleCommand(
                "DECLARE h NUMBER; BEGIN h := DBMS_DATAPUMP.ATTACH(:job, USER); DBMS_DATAPUMP.STOP_JOB(h, 1, 0); END;", conn) { BindByName = true };
            cmd.Parameters.Add("job", job);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not stop Data Pump job {Job}: {Error}", job, ex.Message);
        }
    }

    private static async Task<string?> TryReadTextAsync(OracleConnection conn, string directory, string file, CancellationToken ct)
    {
        try
        {
            await using var cmd = new OracleCommand("SELECT BFILENAME(:dir, :name) FROM dual", conn) { BindByName = true };
            cmd.Parameters.Add("dir", directory);
            cmd.Parameters.Add("name", file);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            using var bfile = reader.GetOracleBFile(0);
            bfile.OpenFile();
            using var text = new StreamReader(bfile, Encoding.UTF8);
            return await text.ReadToEndAsync(ct);
        }
        catch (OracleException)
        {
            return null;
        }
    }

    private async Task DeleteServerFileAsync(OracleConnection conn, string directory, string file)
    {
        try
        {
            await using var cmd = new OracleCommand("BEGIN UTL_FILE.FREMOVE(:dir, :name); END;", conn) { BindByName = true };
            cmd.Parameters.Add("dir", directory);
            cmd.Parameters.Add("name", file);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug("Could not delete {File} from {Directory}: {Error}", file, directory, ex.Message);
        }
    }

    private static async Task<long?> MeasureAsync(OracleConnection conn, CancellationToken ct)
    {
        foreach (var sql in new[] { "SELECT SUM(bytes) FROM dba_segments", "SELECT SUM(bytes) FROM user_segments" })
        {
            try
            {
                await using var cmd = new OracleCommand(sql, conn);
                if (await cmd.ExecuteScalarAsync(ct) is { } v and not DBNull) return Convert.ToInt64(v);
            }
            catch (OracleException) { }
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Z][A-Z0-9_$#]{0,127}$")]
    private static partial Regex SchemaName();
}
