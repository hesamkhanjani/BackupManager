using BackupManager.Models;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Tests;

public class AppDbContextTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private async Task<List<string>> ColumnsAsync(string table)
    {
        await using var db = _db.CreateDbContext();
        return await db.Database.SqlQueryRaw<string>($"SELECT name AS Value FROM pragma_table_info('{table}')").ToListAsync();
    }

    [Fact]
    public async Task UpgradeSchema_adds_columns_missing_from_an_older_database()
    {
        await using (var db = _db.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Services DROP COLUMN Buckets");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Services DROP COLUMN ServerFolder");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Runs DROP COLUMN RawBytes");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Runs DROP COLUMN SourceBytes");
        }
        Assert.DoesNotContain("Buckets", await ColumnsAsync("Services"));

        await using (var db = _db.CreateDbContext())
            await db.UpgradeSchemaAsync();

        Assert.Contains("Buckets", await ColumnsAsync("Services"));
        Assert.Contains("ServerFolder", await ColumnsAsync("Services"));
        Assert.Contains("RawBytes", await ColumnsAsync("Runs"));
        Assert.Contains("SourceBytes", await ColumnsAsync("Runs"));

        var service = await _db.AddServiceAsync(configure: s => s.Items = "a, b");
        await using (var db = _db.CreateDbContext())
        {
            db.Runs.Add(new BackupRun { ServiceId = service.Id, StartedAt = DateTime.UtcNow, RawBytes = 10, SourceBytes = 20 });
            await db.SaveChangesAsync();
        }
        await using (var db = _db.CreateDbContext())
        {
            Assert.Equal("a, b", (await db.Services.SingleAsync()).Items);
            var run = await db.Runs.SingleAsync();
            Assert.Equal(10, run.RawBytes);
            Assert.Equal(20, run.SourceBytes);
        }
    }

    [Fact]
    public async Task UpgradeSchema_changes_nothing_on_a_current_database()
    {
        var before = await ColumnsAsync("Services");
        await using (var db = _db.CreateDbContext())
            await db.UpgradeSchemaAsync();
        await using (var db = _db.CreateDbContext())
            await db.UpgradeSchemaAsync();
        Assert.Equal(before, await ColumnsAsync("Services"));
    }

    [Fact]
    public async Task Timestamps_come_back_as_utc()
    {
        var local = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Local);
        await _db.AddServiceAsync(configure: s =>
        {
            s.CreatedAt = local;
            s.NextRunAt = local.AddHours(1);
        });

        await using var db = _db.CreateDbContext();
        var service = await db.Services.SingleAsync();
        Assert.Equal(DateTimeKind.Utc, service.CreatedAt.Kind);
        Assert.Equal(local.ToUniversalTime(), service.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, service.NextRunAt!.Value.Kind);
        Assert.Equal(local.AddHours(1).ToUniversalTime(), service.NextRunAt);
        Assert.Null(service.LastRunAt);
    }

    [Fact]
    public async Task Service_names_are_unique()
    {
        await _db.AddServiceAsync("main");
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.AddServiceAsync("main"));
    }

    [Fact]
    public async Task Deleting_a_service_deletes_its_runs()
    {
        var keep = await _db.AddServiceAsync("keep");
        var drop = await _db.AddServiceAsync("drop");
        await using (var db = _db.CreateDbContext())
        {
            db.Runs.Add(new BackupRun { ServiceId = keep.Id, StartedAt = DateTime.UtcNow });
            db.Runs.Add(new BackupRun { ServiceId = drop.Id, StartedAt = DateTime.UtcNow });
            db.Runs.Add(new BackupRun { ServiceId = drop.Id, StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = _db.CreateDbContext())
        {
            db.Services.Remove(await db.Services.SingleAsync(s => s.Id == drop.Id));
            await db.SaveChangesAsync();
        }

        await using (var db = _db.CreateDbContext())
            Assert.Equal(keep.Id, (await db.Runs.SingleAsync()).ServiceId);
    }
}
