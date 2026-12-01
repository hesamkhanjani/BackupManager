using BackupManager.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace BackupManager.Services;

public sealed class MongoBackupProvider(BackupStorage storage, ILogger<MongoBackupProvider> logger) : IBackupProvider
{
    public ServiceType Type => ServiceType.MongoDb;

    private const string InstallHint =
        "Install MongoDB Database Tools (mongodump) or set the mongodump path in the service settings.";

    private static string AuthDatabase(BackupService s) => string.IsNullOrWhiteSpace(s.Database) ? "admin" : s.Database.Trim();

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        progress.Report(new("Connecting to MongoDB…"));
        var measure = MeasureAsync(c, ct);
        long? source = null;
        var configFile = Cli.WriteSecretFile(storage.TempDir, ConfigFile(c));
        try
        {
            var psi = Cli.StartInfo(Cli.Find(c.Service.ToolPath, "mongodump"));
            psi.ArgumentList.Add("--config=" + configFile);
            psi.ArgumentList.Add("--archive");
            psi.ArgumentList.Add("--gzip");
            var databases = ListText.Split(c.Service.Items);
            foreach (var db in databases)
                psi.ArgumentList.Add($"--nsInclude={db}.*");
            foreach (var arg in Cli.SplitArgs(c.Service.ExtraArgs))
                psi.ArgumentList.Add(arg);

            var (bytes, log) = await Cli.DumpAsync(psi, InstallHint, output, compress: false, done =>
            {
                if (measure.IsCompletedSuccessfully) source = measure.Result;
                return Estimate.Progress("Dumping", done, Estimate.Expected(hint, source));
            }, progress, ct);

            source ??= measure.IsCompletedSuccessfully ? measure.Result : null;
            var scope = databases.Count == 0 ? "All databases" : $"{databases.Count} databases";
            return new BackupResult($"{scope}, {Fmt.Size(bytes)} archive", log.Length > 0 ? log : null, bytes, source);
        }
        finally
        {
            Cli.TryDelete(configFile);
        }
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        var tool = await Cli.VersionAsync(Cli.Find(c.Service.ToolPath, "mongodump"), InstallHint, ct);
        try
        {
            using var client = Client(c);
            var admin = client.GetDatabase("admin");
            var info = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1), cancellationToken: ct);
            var list = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("listDatabases", 1), cancellationToken: ct);
            var count = list["databases"].AsBsonArray.Count;
            return $"Connected to MongoDB {info["version"]}, {count} databases. Tool: {tool}";
        }
        catch (MongoException ex)
        {
            throw new BackupException($"Connection failed: {ex.Message}", ex.ToString());
        }
        catch (TimeoutException ex)
        {
            throw new BackupException($"Connection failed: {ex.Message}", ex.ToString());
        }
    }

    private static string ConfigFile(ServiceConnection c)
    {
        var s = c.Service;
        var user = c.User.Length > 0 ? Uri.EscapeDataString(c.User) + "@" : "";
        var query = $"authSource={Uri.EscapeDataString(AuthDatabase(s))}&directConnection=true";
        if (s.UseSsl) query += "&tls=true&tlsInsecure=true";
        var uri = $"mongodb://{user}{c.Host}:{s.Port}/?{query}";
        var lines = $"uri: {Yaml(uri)}\n";
        if (c.User.Length > 0) lines += $"password: {Yaml(c.Password)}\n";
        return lines;
    }

    private static string Yaml(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static MongoClient Client(ServiceConnection c)
    {
        var settings = new MongoClientSettings
        {
            Server = new MongoServerAddress(c.Host, c.Service.Port),
            DirectConnection = true,
            UseTls = c.Service.UseSsl,
            AllowInsecureTls = c.Service.UseSsl,
            ServerSelectionTimeout = TimeSpan.FromSeconds(15),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        if (c.User.Length > 0)
            settings.Credential = MongoCredential.CreateCredential(AuthDatabase(c.Service), c.User, c.Password);
        return new MongoClient(settings);
    }

    private async Task<long?> MeasureAsync(ServiceConnection c, CancellationToken ct)
    {
        try
        {
            using var client = Client(c);
            var admin = client.GetDatabase("admin");
            var list = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("listDatabases", 1), cancellationToken: ct);
            return list["totalSize"].ToInt64();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Could not measure database sizes: {Error}", ex.Message);
            return null;
        }
    }
}
