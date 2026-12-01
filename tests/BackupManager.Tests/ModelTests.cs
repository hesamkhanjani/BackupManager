using BackupManager.Models;

namespace BackupManager.Tests;

public class ModelTests
{
    [Fact]
    public void Duration_is_null_until_the_run_finishes()
    {
        var run = new BackupRun { StartedAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        Assert.Null(run.Duration);
        run.FinishedAt = run.StartedAt.AddSeconds(90);
        Assert.Equal(TimeSpan.FromSeconds(90), run.Duration);
    }

    [Fact]
    public void Only_a_successful_run_with_its_file_is_available()
    {
        var run = new BackupRun { Status = RunStatus.Success, FileName = "a.sql.gz" };
        Assert.True(run.IsAvailable);

        run.FileDeleted = true;
        Assert.False(run.IsAvailable);

        Assert.False(new BackupRun { Status = RunStatus.Success }.IsAvailable);
        Assert.False(new BackupRun { Status = RunStatus.Failed, FileName = "a.sql.gz" }.IsAvailable);
        Assert.False(new BackupRun { Status = RunStatus.Running, FileName = "a.sql.gz" }.IsAvailable);
    }

    [Fact]
    public void New_service_defaults()
    {
        var s = new BackupService();
        Assert.Equal(24, s.IntervalHours);
        Assert.Equal(3, s.RetentionCount);
        Assert.True(s.Enabled);
        Assert.Null(s.Items);
        Assert.Null(s.ServerFolder);
    }
}
