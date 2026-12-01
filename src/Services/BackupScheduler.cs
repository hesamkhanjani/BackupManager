using BackupManager.Models;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Services;

public sealed class BackupScheduler(
    IDbContextFactory<AppDbContext> dbFactory,
    BackupEngine engine,
    ILogger<BackupScheduler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await MarkInterruptedRunsAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Scheduler tick failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        List<int> due = [];
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var services = await db.Services.Where(s => s.Enabled).ToListAsync(ct);
            foreach (var s in services)
            {
                var interval = TimeSpan.FromHours(Math.Max(1, s.IntervalHours));
                if (s.NextRunAt is null)
                {
                    s.NextRunAt = now + interval;
                    continue;
                }
                if (s.NextRunAt > now || engine.GetRunning(s.Id) != null) continue;

                var next = s.NextRunAt.Value;
                while (next <= now) next += interval;
                s.NextRunAt = next;
                due.Add(s.Id);
            }
            await db.SaveChangesAsync(ct);
        }

        foreach (var id in due)
        {
            var result = await engine.StartAsync(id, RunTrigger.Scheduled);
            if (result != StartResult.Started) log.LogInformation("Scheduled backup of {ServiceId} skipped: {Reason}", id, result);
        }
        if (due.Count == 0) return;
        engine.NotifyChanged();
    }

    private async Task MarkInterruptedRunsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var stale = await db.Runs.Where(r => r.Status == RunStatus.Running).ToListAsync(ct);
        foreach (var run in stale)
        {
            run.Status = RunStatus.Failed;
            run.FinishedAt ??= DateTime.UtcNow;
            run.Message = "The app stopped while the backup was running";
        }
        await db.SaveChangesAsync(ct);
    }
}
