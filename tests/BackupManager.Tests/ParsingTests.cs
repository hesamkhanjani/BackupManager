using BackupManager.Services;

namespace BackupManager.Tests;

public class ParsingTests
{
    [Theory]
    [InlineData("pg_dumpall (PostgreSQL) 18.6", 18, 6)]
    [InlineData("postgresql-18.6-win-x64.tar.gz", 18, 6)]
    [InlineData("pg_dumpall (PostgreSQL) 9.6.24", 9, 6)]
    public void ParseVersion_reads_major_and_minor(string text, int major, int minor)
    {
        Assert.Equal(new Version(major, minor), PgTools.ParseVersion(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pg_dumpall")]
    [InlineData("version 18")]
    public void ParseVersion_is_null_without_a_version(string text)
    {
        Assert.Null(PgTools.ParseVersion(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SplitArgs_of_nothing_is_empty(string? args)
    {
        Assert.Empty(Cli.SplitArgs(args));
    }

    [Fact]
    public void SplitArgs_splits_on_whitespace()
    {
        Assert.Equal(["--no-owner", "-v", "--clean"], Cli.SplitArgs("  --no-owner \t -v\n--clean "));
    }

    [Fact]
    public void SplitArgs_keeps_quoted_text_together()
    {
        Assert.Equal(
            ["--exclude-database=my db", "--role", "back up"],
            Cli.SplitArgs("--exclude-database=\"my db\" --role \"back up\""));
    }

    [Fact]
    public void Expected_scales_the_source_size_by_the_last_ratio()
    {
        Assert.Equal(100, Estimate.Expected(new BackupHint(200, 100), 50));
    }

    [Fact]
    public void Expected_falls_back_to_whatever_is_known()
    {
        Assert.Equal(200, Estimate.Expected(new BackupHint(200, null), 50));
        Assert.Equal(200, Estimate.Expected(new BackupHint(200, 100), null));
        Assert.Equal(200, Estimate.Expected(new BackupHint(200, 100), 0));
        Assert.Equal(50, Estimate.Expected(new BackupHint(null, null), 50));
        Assert.Equal(50, Estimate.Expected(new BackupHint(0, 100), 50));
        Assert.Null(Estimate.Expected(new BackupHint(null, null), null));
        Assert.Null(Estimate.Expected(new BackupHint(null, 100), 0));
    }
}
