using BackupManager.Models;
using BackupManager.Services;

namespace BackupManager.Tests;

public class RunningJobTests
{
    private static RunningJob Job(double? percent, double secondsAgo, double percentAtStart = 0) => new()
    {
        ServiceId = 1,
        ServiceName = "db",
        StartedAt = DateTime.UtcNow.AddSeconds(-secondsAgo),
        Trigger = RunTrigger.Manual,
        Cts = new CancellationTokenSource(),
        Percent = percent,
        PercentSince = DateTime.UtcNow.AddSeconds(-secondsAgo),
        PercentAtStart = percentAtStart,
    };

    [Fact]
    public void Remaining_is_extrapolated_from_the_progress_so_far()
    {
        var remaining = Job(25, 60).Remaining;
        Assert.NotNull(remaining);
        Assert.InRange(remaining.Value.TotalSeconds, 179, 185);
    }

    [Fact]
    public void Remaining_counts_from_the_first_reported_percentage()
    {
        var remaining = Job(70, 30, percentAtStart: 40).Remaining;
        Assert.NotNull(remaining);
        Assert.InRange(remaining.Value.TotalSeconds, 29, 33);
    }

    [Fact]
    public void Remaining_is_unknown_without_a_percentage()
    {
        Assert.Null(Job(null, 60).Remaining);
        var job = Job(50, 60);
        job.PercentSince = null;
        Assert.Null(job.Remaining);
    }

    [Fact]
    public void Remaining_waits_for_enough_time_and_progress()
    {
        Assert.Null(Job(50, 2).Remaining);
        Assert.Null(Job(1, 60).Remaining);
    }

    [Fact]
    public void Remaining_is_hidden_when_finished()
    {
        Assert.Null(Job(100, 60).Remaining);
    }
}
