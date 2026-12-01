using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BackupManager.Models;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<BackupService> Services => Set<BackupService>();
    public DbSet<BackupRun> Runs => Set<BackupRun>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<BackupService>().HasIndex(s => s.Name).IsUnique();
        b.Entity<BackupService>().Property(s => s.Items).HasColumnName("Buckets");

        b.Entity<BackupRun>()
            .HasOne(r => r.Service).WithMany()
            .HasForeignKey(r => r.ServiceId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<BackupRun>().HasIndex(r => new { r.ServiceId, r.StartedAt });
        b.Entity<BackupRun>().Ignore(r => r.Duration).Ignore(r => r.IsAvailable);
    }

    public async Task UpgradeSchemaAsync()
    {
        var conn = Database.GetDbConnection();
        await conn.OpenAsync();
        var columns = new[]
        {
            ("Runs", "RawBytes", "INTEGER"),
            ("Runs", "SourceBytes", "INTEGER"),
            ("Services", "Buckets", "TEXT"),
            ("Services", "ServerFolder", "TEXT"),
        };
        foreach (var (table, column, type) in columns)
        {
            await using var check = conn.CreateCommand();
            check.CommandText = $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) > 0) continue;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type} NULL";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        b.Properties<DateTime>().HaveConversion<UtcConverter>();
        b.Properties<DateTime?>().HaveConversion<UtcConverter>();
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
