using System.Collections.Concurrent;
using BackupManager.Models;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Services;

public enum StartResult
{
    Started,
    NotFound,
    AlreadyRunning,
}

public sealed class RunningJob
{
    public required int ServiceId { get; init; }
    public required string ServiceName { get; init; }
    public required DateTime StartedAt { get; init; }
    public required RunTrigger Trigger { get; init; }
    public required CancellationTokenSource Cts { get; init; }
    public int RunId { get; set; }
    public string Progress { get; set; } = "Starting…";

    public double? Percent { get; set; }

    public TimeSpan? Remaining
    {
        get
        {
            if (Percent is not { } p || p >= 100 || PercentSince is not { } since) return null;
            var elapsed = DateTime.UtcNow - since;
            var gained = p - PercentAtStart;
            return elapsed < TimeSpan.FromSeconds(5) || gained < 2 ? null : elapsed * ((100 - p) / gained);
        }
    }

    public DateTime? PercentSince { get; set; }
    public double PercentAtStart { get; set; }
}

public sealed class BackupEngine(
    IDbContextFactory<AppDbContext> dbFactory,
    BackupStorage storage,
    SecretProtector secrets,
    IEnumerable<IBackupProvider> providers,
    IHostApplicationLifetime lifetime,
    ILogger<BackupEngine> log)
{
    private readonly ConcurrentDictionary<int, RunningJob> _running = new();
    private readonly Dictionary<ServiceType, IBackupProvider> _providers = providers.ToDictionary(p => p.Type);

    public event Action? Changed;

    public event Action? ProgressChanged;

    public RunningJob? GetRunning(int serviceId) => _running.GetValueOrDefault(serviceId);

    public IReadOnlyList<RunningJob> Running => _running.Values.OrderBy(j => j.StartedAt).ToList();

    public void NotifyChanged() => Raise(Changed);

    public async Task<StartResult> StartAsync(int serviceId, RunTrigger trigger)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var service = await db.Services.FindAsync(serviceId);
        if (service is null) return StartResult.NotFound;

        var job = new RunningJob
        {
            ServiceId = serviceId,
            ServiceName = service.Name,
            StartedAt = DateTime.UtcNow,
            Trigger = trigger,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping),
        };
        if (!_running.TryAdd(serviceId, job))
        {
            job.Cts.Dispose();
            return StartResult.AlreadyRunning;
        }

        try
        {
            var run = new BackupRun
            {
                ServiceId = serviceId,
                Status = RunStatus.Running,
                Trigger = trigger,
                StartedAt = job.StartedAt,
            };
            db.Runs.Add(run);
            service.LastRunAt = job.StartedAt;
            await db.SaveChangesAsync();
            job.RunId = run.Id;
        }
        catch
        {
            _running.TryRemove(serviceId, out _);
            job.Cts.Dispose();
            throw;
        }

        _ = Task.Run(() => ExecuteAsync(job));
        NotifyChanged();
        return StartResult.Started;
    }

    public bool Cancel(int serviceId)
    {
        if (!_running.TryGetValue(serviceId, out var job)) return false;
        job.Progress = "Cancelling…";
        job.Cts.Cancel();
        Raise(ProgressChanged);
        return true;
    }

    public async Task<string> TestConnectionAsync(BackupService service, string? secret, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var connection = new ServiceConnection(service, secret);
        return await Provider(service.Type).TestAsync(connection, timeout.Token);
    }

    private async Task ExecuteAsync(RunningJob job)
    {
        var ct = job.Cts.Token;
        var status = RunStatus.Failed;
        string? message = null, details = null, fileName = null, sha = null, partial = null;
        long? size = null, rawBytes = null, sourceBytes = null;
        var lastReport = DateTime.MinValue;
        var progress = new InlineProgress(p =>
        {
            job.Progress = p.Text;
            if (p.Percent is { } first && job.Percent is null)
            {
                job.PercentSince = DateTime.UtcNow;
                job.PercentAtStart = first;
            }
            job.Percent = p.Percent ?? job.Percent;
            if (DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(900)) return;
            lastReport = DateTime.UtcNow;
            Raise(ProgressChanged);
        });

        try
        {
            BackupService service;
            BackupHint hint;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                service = await db.Services.AsNoTracking().SingleAsync(s => s.Id == job.ServiceId, ct);
                hint = await db.Runs.AsNoTracking()
                    .Where(r => r.ServiceId == job.ServiceId && r.Status == RunStatus.Success && r.RawBytes != null)
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => new BackupHint(r.RawBytes, r.SourceBytes))
                    .FirstOrDefaultAsync(ct) ?? new BackupHint(null, null);
            }

            var connection = new ServiceConnection(service, secrets.Unprotect(service.ProtectedPassword));
            fileName = BackupStorage.BuildFileName(service, job.StartedAt, ServiceTypes.Get(service.Type).Extension);
            var path = storage.FilePath(service.Id, fileName);
            Directory.CreateDirectory(storage.ServiceDir(service.Id));
            partial = path + ".partial";

            BackupResult result;
            await using (var fs = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                result = await Provider(service.Type).BackupAsync(connection, fs, hint, progress, ct);
            }

            File.Move(partial, path);
            partial = null;
            job.Percent = 100;
            progress.Report(new("Calculating checksum…", 100));
            Raise(ProgressChanged);
            size = new FileInfo(path).Length;
            sha = await BackupStorage.Sha256Async(path, CancellationToken.None);
            status = RunStatus.Success;
            message = result.Summary;
            details = result.Log;
            rawBytes = result.RawBytes;
            sourceBytes = result.SourceBytes;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = RunStatus.Cancelled;
            message = lifetime.ApplicationStopping.IsCancellationRequested ? "The app was stopped" : "Cancelled by user";
            fileName = null;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Backup of service {ServiceId} failed", job.ServiceId);
            status = RunStatus.Failed;
            message = ex.Message;
            details = ex is BackupException be ? be.Details : ex.ToString();
            fileName = null;
        }
        finally
        {
            if (partial != null) TryDelete(partial);
        }

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var run = await db.Runs.FindAsync(job.RunId);
            if (run != null)
            {
                run.Status = status;
                run.FinishedAt = DateTime.UtcNow;
                run.FileName = fileName;
                run.SizeBytes = size;
                run.Sha256 = sha;
                run.RawBytes = rawBytes;
                run.SourceBytes = sourceBytes;
                run.Message = message;
                run.Details = details;
                await db.SaveChangesAsync();
            }
            if (status == RunStatus.Success)
                await ApplyRetentionAsync(db, job.ServiceId);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not record result of backup run {RunId}", job.RunId);
        }
        finally
        {
            _running.TryRemove(job.ServiceId, out _);
            job.Cts.Dispose();
            NotifyChanged();
        }
    }

    public async Task ApplyRetentionAsync(AppDbContext db, int serviceId)
    {
        var service = await db.Services.FindAsync(serviceId);
        if (service is null) return;
        var keep = Math.Max(1, service.RetentionCount);
        var expired = await db.Runs
            .Where(r => r.ServiceId == serviceId && r.Status == RunStatus.Success && !r.FileDeleted && r.Trigger != RunTrigger.Upload)
            .OrderByDescending(r => r.StartedAt)
            .Skip(keep)
            .ToListAsync();
        foreach (var run in expired)
        {
            try
            {
                storage.DeleteFile(run, $"Retention (keep {keep})");
            }
            catch (IOException ex)
            {
                log.LogWarning(ex, "Retention could not delete run {RunId}", run.Id);
            }
        }
        await db.SaveChangesAsync();
    }

    private IBackupProvider Provider(ServiceType type) =>
        _providers.TryGetValue(type, out var provider) ? provider : throw new BackupException($"Unsupported service type {type}");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
    }

    private void Raise(Action? handler)
    {
        if (handler is null) return;
        foreach (var d in handler.GetInvocationList())
        {
            try
            {
                ((Action)d)();
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "Change handler failed");
            }
        }
    }

    private sealed class InlineProgress(Action<BackupProgress> report) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => report(value);
    }
}
