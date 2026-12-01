using System.Text;
using BackupManager.Models;
using Npgsql;

namespace BackupManager.Services;

public sealed class PostgresBackupProvider(PgToolsInstaller tools, ILogger<PostgresBackupProvider> logger) : IBackupProvider
{
    public ServiceType Type => ServiceType.Postgres;

    private static string InstallHint => OperatingSystem.IsWindows()
        ? "Use the full app package (with the tools folder), install PostgreSQL command line tools, or set the pg_dumpall path in the service settings."
        : "Use the full app package (with the tools folder), install postgresql-client, or set the pg_dumpall path in the service settings.";

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Service.ToolPath))
        {
            progress.Report(new("Preparing PostgreSQL tools…"));
            await tools.EnsureAsync(ct);
        }
        progress.Report(new("Connecting to PostgreSQL…"));
        var measure = MeasureAsync(c, ct);
        long? source = null;

        var (raw, log) = await Cli.DumpAsync(StartInfo(c, globalsOnly: false), InstallHint, output, compress: true, bytes =>
        {
            if (measure.IsCompletedSuccessfully) source = measure.Result;
            return Estimate.Progress("Dumping", bytes, Estimate.Expected(hint, source));
        }, progress, ct);

        source ??= measure.IsCompletedSuccessfully ? measure.Result : null;
        return new BackupResult($"Full instance dump, {Fmt.Size(raw)} uncompressed", log.Length > 0 ? log : null, raw, source);
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Service.ToolPath)) await tools.EnsureAsync(ct);
        var version = await Cli.VersionAsync(PgTools.Resolve(c.Service.ToolPath), InstallHint, ct);
        using var proc = Cli.Start(StartInfo(c, globalsOnly: true), InstallHint);
        var stderr = new StringBuilder();
        var stderrTask = Cli.ReadLimitedAsync(proc.StandardError, stderr);
        await using var kill = ct.Register(() => Cli.Kill(proc));
        await proc.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
        await proc.WaitForExitAsync(ct);
        await stderrTask;
        if (proc.ExitCode != 0)
            throw new BackupException($"Connection failed: {Cli.FirstLine(stderr.ToString())}", stderr.ToString());
        return $"Connected ({version})";
    }

    private static System.Diagnostics.ProcessStartInfo StartInfo(ServiceConnection c, bool globalsOnly)
    {
        var s = c.Service;
        var psi = Cli.StartInfo(PgTools.Resolve(s.ToolPath));
        PgTools.Prepare(psi);
        psi.ArgumentList.Add("--host=" + c.Host);
        psi.ArgumentList.Add("--port=" + s.Port);
        psi.ArgumentList.Add("--username=" + c.User);
        psi.ArgumentList.Add("--no-password");
        if (!string.IsNullOrWhiteSpace(s.Database))
            psi.ArgumentList.Add("--database=" + s.Database.Trim());
        foreach (var arg in Cli.SplitArgs(s.ExtraArgs))
            psi.ArgumentList.Add(arg);
        if (globalsOnly)
            psi.ArgumentList.Add("--globals-only");
        psi.Environment["PGPASSWORD"] = c.Password;
        psi.Environment["PGCONNECT_TIMEOUT"] = "15";
        return psi;
    }

    private async Task<long?> MeasureAsync(ServiceConnection c, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var csb = new NpgsqlConnectionStringBuilder
            {
                Host = c.Host,
                Port = c.Service.Port,
                Username = c.User,
                Password = c.Secret,
                Database = string.IsNullOrWhiteSpace(c.Service.Database) ? "postgres" : c.Service.Database.Trim(),
                Timeout = 15,
                CommandTimeout = 60,
                Pooling = false,
                ApplicationName = "BackupManager",
            };

            var databases = new List<string>();
            await using (var conn = new NpgsqlConnection(csb.ConnectionString))
            {
                await conn.OpenAsync(timeout.Token);
                await using var cmd = new NpgsqlCommand("SELECT datname FROM pg_database WHERE datallowconn AND datname <> 'template0'", conn);
                await using var reader = await cmd.ExecuteReaderAsync(timeout.Token);
                while (await reader.ReadAsync(timeout.Token)) databases.Add(reader.GetString(0));
            }

            long total = 0;
            foreach (var db in databases)
            {
                csb.Database = db;
                await using var conn = new NpgsqlConnection(csb.ConnectionString);
                await conn.OpenAsync(timeout.Token);
                await using var cmd = new NpgsqlCommand("""
                    SELECT coalesce(sum(pg_table_size(c.oid)), 0)::bigint + pg_table_size('pg_catalog.pg_largeobject')
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE c.relkind = 'r' AND n.nspname NOT IN ('pg_catalog', 'information_schema')
                      AND n.nspname NOT LIKE 'pg\_toast%' AND n.nspname NOT LIKE 'pg\_temp%'
                    """, conn);
                total += Convert.ToInt64(await cmd.ExecuteScalarAsync(timeout.Token));
            }
            return total;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Could not measure database sizes: {Error}", ex.Message);
            return null;
        }
    }
}
