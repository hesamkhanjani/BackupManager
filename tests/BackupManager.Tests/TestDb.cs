using BackupManager.Models;
using BackupManager.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Tests;

public sealed class TestDb : IDbContextFactory<AppDbContext>, IDisposable
{
    private readonly DbContextOptions<AppDbContext> _options;

    public TestDb()
    {
        Root = Path.Combine(Path.GetTempPath(), "bm-tests-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(Root);
        Paths = new AppPaths(Root, Path.Combine(Root, "backups"));
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(Root, "app.db"), Pooling = false };
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection.ConnectionString).Options;
        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public string Root { get; }

    public AppPaths Paths { get; }

    public AppDbContext CreateDbContext() => new(_options);

    public async Task<BackupService> AddServiceAsync(string name = "db", Action<BackupService>? configure = null)
    {
        var service = new BackupService
        {
            Name = name,
            Type = ServiceType.Postgres,
            Host = "localhost",
            Port = 5432,
            Username = "postgres",
            CreatedAt = DateTime.UtcNow,
        };
        configure?.Invoke(service);
        await using var db = CreateDbContext();
        db.Services.Add(service);
        await db.SaveChangesAsync();
        return service;
    }

    public void Dispose()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }
}
