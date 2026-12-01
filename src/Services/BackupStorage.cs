using System.Security.Cryptography;
using System.Text;
using BackupManager.Models;

namespace BackupManager.Services;

public sealed class BackupStorage(AppPaths paths, ILogger<BackupStorage> log)
{
    public string Root => paths.BackupDir;

    public string ServiceDir(int serviceId) => Path.Combine(paths.BackupDir, $"service-{serviceId}");

    public string TempDir
    {
        get
        {
            var dir = Path.Combine(paths.BackupDir, ".tmp");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public string FilePath(int serviceId, string fileName) =>
        Path.Combine(ServiceDir(serviceId), Path.GetFileName(fileName));

    public static string BuildFileName(BackupService service, DateTime startedUtc, string extension, string? suffix = null)
    {
        var slug = Slug(service.Name);
        if (slug.Length == 0) slug = $"service{service.Id}";
        var tag = suffix is null ? "" : $"_{suffix}";
        return $"{slug}_{startedUtc:yyyyMMdd-HHmmss}{tag}{extension}";
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (c is '-' or '_' or ' ' or '.' && sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
    }

    public void DeleteFile(BackupRun run, string reason)
    {
        if (run.FileName != null)
        {
            var path = FilePath(run.ServiceId, run.FileName);
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException ex)
            {
                log.LogWarning(ex, "Could not delete {Path}", path);
                throw;
            }
        }
        run.FileDeleted = true;
        run.DeletedAt = DateTime.UtcNow;
        run.DeleteReason = reason;
    }

    public void DeleteServiceDir(int serviceId)
    {
        var dir = ServiceDir(serviceId);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public (long Free, long Total)? DiskSpace()
    {
        try
        {
            Directory.CreateDirectory(Root);
            static string WithSep(string p) => Path.EndsInDirectorySeparator(p) ? p : p + Path.DirectorySeparatorChar;
            var full = WithSep(Path.GetFullPath(Root));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && full.StartsWith(WithSep(d.RootDirectory.FullName), comparison))
                .MaxBy(d => d.RootDirectory.FullName.Length);
            return drive is null ? null : (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
