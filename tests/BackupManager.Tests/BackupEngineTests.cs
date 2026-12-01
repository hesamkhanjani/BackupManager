using BackupManager.Models;
using BackupManager.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupManager.Tests;

public class BackupEngineTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly BackupStorage _storage;
    private readonly BackupEngine _engine;

    public BackupEngineTests()
    {
        _storage = new BackupStorage(_db.Paths, NullLogger<BackupStorage>.Instance);
        _engine = new BackupEngine(
            _db,
            _storage,
            new SecretProtector(new EphemeralDataProtectionProvider()),
            new IBackupProvider[]
            {
                new PostgresBackupProvider(new PgToolsInstaller(_db.Paths, NullLogger<PgToolsInstaller>.Instance), NullLogger<PostgresBackupProvider>.Instance),
                new MinioBackupProvider(_storage),
            },
            new Lifetime(),
            NullLogger<BackupEngine>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private static readonly DateTime Day = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private async Task<int> AddRunAsync(int serviceId, int day, RunTrigger trigger = RunTrigger.Scheduled, RunStatus status = RunStatus.Success)
    {
        var run = new BackupRun
        {
            ServiceId = serviceId,
            Status = status,
            Trigger = trigger,
            StartedAt = Day.AddDays(day),
            FinishedAt = Day.AddDays(day).AddMinutes(1),
            FileName = status == RunStatus.Success ? $"s{serviceId}-day{day}-{trigger}.gz" : null,
        };
        if (run.FileName != null)
        {
            Directory.CreateDirectory(_storage.ServiceDir(serviceId));
            await File.WriteAllTextAsync(_storage.FilePath(serviceId, run.FileName), "data");
        }
        await using var db = _db.CreateDbContext();
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<BackupRun> RunAsync(int id)
    {
        await using var db = _db.CreateDbContext();
        return await db.Runs.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task ApplyRetentionAsync(int serviceId)
    {
        await using var db = _db.CreateDbContext();
        await _engine.ApplyRetentionAsync(db, serviceId);
    }

    [Fact]
    public async Task Retention_keeps_the_newest_backups_and_deletes_older_files()
    {
        var service = await _db.AddServiceAsync(configure: s => s.RetentionCount = 2);
        var day1 = await AddRunAsync(service.Id, 1);
        var day2 = await AddRunAsync(service.Id, 2);
        var day3 = await AddRunAsync(service.Id, 3, RunTrigger.Manual);
        var day4 = await AddRunAsync(service.Id, 4);

        await ApplyRetentionAsync(service.Id);

        foreach (var id in new[] { day1, day2 })
        {
            var old = await RunAsync(id);
            Assert.True(old.FileDeleted);
            Assert.NotNull(old.DeletedAt);
            Assert.Contains("2", old.DeleteReason);
            Assert.False(File.Exists(_storage.FilePath(service.Id, old.FileName!)));
        }
        foreach (var id in new[] { day3, day4 })
        {
            var kept = await RunAsync(id);
            Assert.True(kept.IsAvailable);
            Assert.True(File.Exists(_storage.FilePath(service.Id, kept.FileName!)));
        }
    }

    [Fact]
    public async Task Retention_never_removes_uploaded_files()
    {
        var service = await _db.AddServiceAsync(configure: s => s.RetentionCount = 1);
        var upload = await AddRunAsync(service.Id, 1, RunTrigger.Upload);
        var old = await AddRunAsync(service.Id, 2);
        var latest = await AddRunAsync(service.Id, 3);

        await ApplyRetentionAsync(service.Id);

        Assert.True((await RunAsync(upload)).IsAvailable);
        Assert.True((await RunAsync(old)).FileDeleted);
        Assert.True((await RunAsync(latest)).IsAvailable);
    }

    [Fact]
    public async Task Retention_ignores_failed_runs_and_other_services()
    {
        var service = await _db.AddServiceAsync("a", s => s.RetentionCount = 1);
        var other = await _db.AddServiceAsync("b", s => s.RetentionCount = 1);
        var good = await AddRunAsync(service.Id, 1);
        var failed = await AddRunAsync(service.Id, 2, status: RunStatus.Failed);
        var otherOld = await AddRunAsync(other.Id, 1);
        var otherNew = await AddRunAsync(other.Id, 5);

        await ApplyRetentionAsync(service.Id);

        Assert.True((await RunAsync(good)).IsAvailable);
        Assert.False((await RunAsync(failed)).FileDeleted);
        Assert.True((await RunAsync(otherOld)).IsAvailable);
        Assert.True((await RunAsync(otherNew)).IsAvailable);
    }

    [Fact]
    public async Task Retention_keeps_at_least_one_backup()
    {
        var service = await _db.AddServiceAsync(configure: s => s.RetentionCount = 0);
        var old = await AddRunAsync(service.Id, 1);
        var latest = await AddRunAsync(service.Id, 2);

        await ApplyRetentionAsync(service.Id);

        Assert.True((await RunAsync(old)).FileDeleted);
        Assert.True((await RunAsync(latest)).IsAvailable);
    }

    [Fact]
    public async Task Retention_of_an_unknown_service_does_nothing()
    {
        await ApplyRetentionAsync(12345);
    }

    [Fact]
    public async Task Start_reports_an_unknown_service()
    {
        Assert.Equal(StartResult.NotFound, await _engine.StartAsync(12345, RunTrigger.Manual));
        Assert.Empty(_engine.Running);
    }

    [Fact]
    public void Cancel_without_a_running_job_returns_false()
    {
        Assert.False(_engine.Cancel(1));
        Assert.Null(_engine.GetRunning(1));
    }

    [Fact]
    public void NotifyChanged_reaches_every_listener_even_when_one_throws()
    {
        var calls = 0;
        _engine.Changed += () => throw new InvalidOperationException("broken page");
        _engine.Changed += () => calls++;

        _engine.NotifyChanged();

        Assert.Equal(1, calls);
    }
}
