using BackupManager.Services;

namespace BackupManager.Tests;

public class LinuxSnapshotTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ; ")]
    public void No_paths_means_the_whole_file_system(string? text)
    {
        Assert.Equal(["/"], LinuxSnapshotProvider.ParsePaths(text));
    }

    [Fact]
    public void Paths_keep_their_spaces_and_split_on_commas_semicolons_and_lines()
    {
        Assert.Equal(
            ["/srv/my app", "/etc", "/home/a b", "/var/www"],
            LinuxSnapshotProvider.ParsePaths("/srv/my app, /etc;/home/a b\r\n/var/www"));
    }

    [Fact]
    public void Trailing_slashes_are_dropped_and_repeats_listed_once()
    {
        Assert.Equal(["/etc", "/"], LinuxSnapshotProvider.ParsePaths("/etc/, /etc, /"));
    }

    [Fact]
    public void Relative_paths_are_rejected()
    {
        var ex = Assert.Throws<BackupException>(() => LinuxSnapshotProvider.ParsePaths("/etc, srv/app"));
        Assert.Contains("srv/app", ex.Message);
    }

    [Fact]
    public void Gnu_tar_excludes_every_system_path_anchored_at_the_root()
    {
        var excludes = LinuxSnapshotProvider.Excludes(gnu: true);
        Assert.Contains("--exclude='/proc'", excludes);
        Assert.Contains("--exclude='/var/run'", excludes);
    }

    [Fact]
    public void Busybox_tar_gets_only_nested_excludes_without_the_leading_slash()
    {
        var excludes = LinuxSnapshotProvider.Excludes(gnu: false);
        Assert.Contains("--exclude='var/run'", excludes);
        Assert.DoesNotContain("proc", excludes);
    }

    [Fact]
    public void The_root_is_expanded_to_its_top_level_entries_without_system_folders()
    {
        Assert.Equal(
            ["/bin", "/etc", "/home", "/srv", "/var"],
            LinuxSnapshotProvider.RootTargets(["proc", "etc", "sys", "home", ".", "dev", "srv", "run", "bin", "tmp", "var", "", "swapfile"]));
    }

    [Fact]
    public void Gnu_tar_keeps_acls_when_available_and_never_compresses_on_the_server()
    {
        var withAcls = LinuxSnapshotProvider.TarCommand(new("", Gnu: true, Acls: true), "", "'/etc'");
        var busybox = LinuxSnapshotProvider.TarCommand(new("", Gnu: false, Acls: false), "", "'/etc'");
        Assert.Contains("--acls --xattrs", withAcls);
        Assert.DoesNotContain("--gzip", withAcls);
        Assert.StartsWith("tar -cf - ", busybox);
    }

    [Fact]
    public void Permission_warnings_are_counted_and_noise_is_removed()
    {
        const string log = "tar: Removing leading `/' from member names\ntar: /srv/secret: Warning: Cannot open: Permission denied\ntar: /run/x.sock: socket ignored\ntar: /root: Cannot open: Permission denied\n";
        var clean = LinuxSnapshotProvider.CleanLog(log);
        Assert.Equal(2, LinuxSnapshotProvider.CountDenied(clean));
        Assert.DoesNotContain("Removing leading", clean);
        Assert.DoesNotContain("socket ignored", clean);
    }
}
