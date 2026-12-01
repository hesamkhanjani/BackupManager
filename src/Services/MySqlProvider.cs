using BackupManager.Models;
using MySqlConnector;

namespace BackupManager.Services;

public class MySqlBackupProvider(BackupStorage storage, ILogger<MySqlBackupProvider> logger) : IBackupProvider
{
    public virtual ServiceType Type => ServiceType.MySql;

    protected virtual string[] ToolNames => ["mysqldump", "mariadb-dump"];

    private string Tool(BackupService s) => Cli.Find(s.ToolPath, ToolNames);

    private string InstallHint => OperatingSystem.IsWindows()
        ? $"Install the {ServiceTypes.Get(Type).Name} client tools or set the {ToolNames[0]} path in the service settings."
        : $"Install the {ServiceTypes.Get(Type).Name} client package (for example mysql-client or mariadb-client) or set the {ToolNames[0]} path in the service settings.";

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        progress.Report(new($"Connecting to {ServiceTypes.Get(Type).Name}…"));
        var measure = MeasureAsync(c, ct);
        long? source = null;
        var secretFile = Cli.WriteSecretFile(storage.TempDir, OptionFile(c.Password));
        try
        {
            var psi = Cli.StartInfo(Tool(c.Service));
            psi.ArgumentList.Add("--defaults-extra-file=" + secretFile);
            psi.ArgumentList.Add("--host=" + c.Host);
            psi.ArgumentList.Add("--port=" + c.Service.Port);
            psi.ArgumentList.Add("--user=" + c.User);
            psi.ArgumentList.Add("--protocol=TCP");
            psi.ArgumentList.Add("--single-transaction");
            psi.ArgumentList.Add("--routines");
            psi.ArgumentList.Add("--events");
            psi.ArgumentList.Add("--triggers");
            psi.ArgumentList.Add("--hex-blob");
            psi.ArgumentList.Add("--default-character-set=utf8mb4");
            foreach (var arg in Cli.SplitArgs(c.Service.ExtraArgs))
                psi.ArgumentList.Add(arg);
            var databases = ListText.Split(c.Service.Items);
            if (databases.Count == 0)
            {
                psi.ArgumentList.Add("--all-databases");
            }
            else
            {
                psi.ArgumentList.Add("--databases");
                foreach (var db in databases) psi.ArgumentList.Add(db);
            }

            var (raw, log) = await Cli.DumpAsync(psi, InstallHint, output, compress: true, bytes =>
            {
                if (measure.IsCompletedSuccessfully) source = measure.Result;
                return Estimate.Progress("Dumping", bytes, Estimate.Expected(hint, source));
            }, progress, ct);

            source ??= measure.IsCompletedSuccessfully ? measure.Result : null;
            var scope = databases.Count == 0 ? "All databases" : $"{databases.Count} databases";
            return new BackupResult($"{scope}, {Fmt.Size(raw)} uncompressed", log.Length > 0 ? log : null, raw, source);
        }
        finally
        {
            Cli.TryDelete(secretFile);
        }
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        var tool = await Cli.VersionAsync(Tool(c.Service), InstallHint, ct);
        await using var conn = new MySqlConnection(ConnectionString(c));
        try
        {
            await conn.OpenAsync(ct);
        }
        catch (MySqlException ex)
        {
            throw new BackupException($"Connection failed: {ex.Message}", ex.ToString());
        }
        await using var cmd = new MySqlCommand("SELECT VERSION()", conn);
        var version = await cmd.ExecuteScalarAsync(ct);
        return $"Connected to server {version}. Tool: {tool}";
    }

    private static string OptionFile(string password)
    {
        var escaped = password.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"[client]\npassword=\"{escaped}\"\n";
    }

    private static string ConnectionString(ServiceConnection c) => new MySqlConnectionStringBuilder
    {
        Server = c.Host,
        Port = (uint)c.Service.Port,
        UserID = c.User,
        Password = c.Password,
        SslMode = MySqlSslMode.Preferred,
        AllowPublicKeyRetrieval = true,
        ConnectionTimeout = 15,
        Pooling = false,
    }.ConnectionString;

    private async Task<long?> MeasureAsync(ServiceConnection c, CancellationToken ct)
    {
        try
        {
            await using var conn = new MySqlConnection(ConnectionString(c));
            await conn.OpenAsync(ct);
            await using var cmd = new MySqlCommand("""
                SELECT COALESCE(SUM(data_length + index_length), 0) FROM information_schema.tables
                WHERE table_schema NOT IN ('information_schema', 'performance_schema', 'sys')
                """, conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Could not measure database sizes: {Error}", ex.Message);
            return null;
        }
    }
}

public sealed class MariaDbBackupProvider(BackupStorage storage, ILogger<MySqlBackupProvider> logger) : MySqlBackupProvider(storage, logger)
{
    public override ServiceType Type => ServiceType.MariaDb;

    protected override string[] ToolNames => ["mariadb-dump", "mysqldump"];
}
