using BackupManager.Models;
using BackupManager.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupManager.Tests;

public class BackupStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bm-tests-" + Guid.NewGuid().ToString("n"));
    private readonly BackupStorage _storage;

    public BackupStorageTests()
    {
        _storage = new BackupStorage(new AppPaths(_root, Path.Combine(_root, "backups")), NullLogger<BackupStorage>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly DateTime Started = new(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Theory]
    [InlineData("My DB.prod", "my-db-prod_20250102-030405.sql.gz")]
    [InlineData("  a  -  b__c  ", "a-b-c_20250102-030405.sql.gz")]
    [InlineData("--Main--", "main_20250102-030405.sql.gz")]
    [InlineData("انبار 2", "2_20250102-030405.sql.gz")]
    public void BuildFileName_makes_a_safe_slug(string name, string expected)
    {
        Assert.Equal(expected, BackupStorage.BuildFileName(new BackupService { Name = name }, Started, ".sql.gz"));
    }

    [Fact]
    public void BuildFileName_uses_the_id_when_the_name_has_no_latin_characters()
    {
        var service = new BackupService { Id = 7, Name = "پایگاه داده" };
        Assert.Equal("service7_20250102-030405.tar.gz", BackupStorage.BuildFileName(service, Started, ".tar.gz"));
    }

    [Fact]
    public void BuildFileName_appends_the_suffix()
    {
        var service = new BackupService { Name = "db" };
        Assert.Equal("db_20250102-030405_upload.sql.gz", BackupStorage.BuildFileName(service, Started, ".sql.gz", "upload"));
    }

    [Fact]
    public void Every_service_type_has_metadata()
    {
        foreach (var type in Enum.GetValues<ServiceType>())
        {
            var info = ServiceTypes.Get(type);
            Assert.StartsWith(".", info.Extension);
            Assert.InRange(info.DefaultPort, 1, 65535);
        }
        Assert.Equal(".sql.gz", ServiceTypes.Get(ServiceType.Postgres).Extension);
        Assert.Equal(".rdb.gz", ServiceTypes.Get(ServiceType.Redis).Extension);
    }

    [Fact]
    public void FilePath_stays_inside_the_service_folder()
    {
        var expected = Path.Combine(_root, "backups", "service-3", "evil.gz");
        Assert.Equal(expected, _storage.FilePath(3, "evil.gz"));
        Assert.Equal(expected, _storage.FilePath(3, "../../evil.gz"));
        Assert.Equal(expected, _storage.FilePath(3, Path.Combine("sub", "evil.gz")));
    }

    [Fact]
    public void TempDir_is_created_on_first_use()
    {
        var dir = _storage.TempDir;
        Assert.True(Directory.Exists(dir));
        Assert.Equal(Path.Combine(_storage.Root, ".tmp"), dir);
    }

    [Fact]
    public async Task Sha256Async_hashes_the_file()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "abc.txt");
        await File.WriteAllTextAsync(path, "abc");
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await BackupStorage.Sha256Async(path));
    }

    [Fact]
    public void DeleteFile_removes_the_file_and_keeps_the_row()
    {
        var run = new BackupRun { ServiceId = 1, FileName = "a.sql.gz", Status = RunStatus.Success };
        var path = _storage.FilePath(1, run.FileName);
        Directory.CreateDirectory(_storage.ServiceDir(1));
        File.WriteAllText(path, "data");

        _storage.DeleteFile(run, "manual");

        Assert.False(File.Exists(path));
        Assert.True(run.FileDeleted);
        Assert.Equal("manual", run.DeleteReason);
        Assert.NotNull(run.DeletedAt);
        Assert.Equal("a.sql.gz", run.FileName);
        Assert.False(run.IsAvailable);
    }

    [Fact]
    public void DeleteFile_marks_the_row_even_when_the_file_is_already_gone()
    {
        var run = new BackupRun { ServiceId = 1, FileName = "missing.sql.gz" };
        _storage.DeleteFile(run, "cleanup");
        Assert.True(run.FileDeleted);

        var noFile = new BackupRun { ServiceId = 1 };
        _storage.DeleteFile(noFile, "cleanup");
        Assert.True(noFile.FileDeleted);
    }

    [Fact]
    public void DeleteServiceDir_removes_only_that_service()
    {
        Directory.CreateDirectory(_storage.ServiceDir(1));
        Directory.CreateDirectory(_storage.ServiceDir(2));
        File.WriteAllText(_storage.FilePath(1, "a.gz"), "x");

        _storage.DeleteServiceDir(1);
        _storage.DeleteServiceDir(99);

        Assert.False(Directory.Exists(_storage.ServiceDir(1)));
        Assert.True(Directory.Exists(_storage.ServiceDir(2)));
    }

    [Fact]
    public void DiskSpace_reports_the_drive_of_the_backup_folder()
    {
        var space = _storage.DiskSpace();
        Assert.NotNull(space);
        Assert.True(space.Value.Total > 0);
        Assert.InRange(space.Value.Free, 0, space.Value.Total);
    }
}
