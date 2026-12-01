using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace BackupManager.Services;

public enum PgToolSource { None, System, Bundled }

public sealed record PgToolStatus(PgToolSource Source, string? Path, Version? Version, string Message);

public static partial class PgTools
{
    public static string ExeName => OperatingSystem.IsWindows() ? "pg_dumpall.exe" : "pg_dumpall";

    public static PgToolStatus Status { get; internal set; } = new(PgToolSource.None, null, null, "Not checked yet");

    internal static string? BundledLibDir { get; set; }

    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        return Status.Path ?? SystemCandidates().FirstOrDefault() ?? ExeName;
    }

    public static void Prepare(ProcessStartInfo psi)
    {
        if (BundledLibDir is { } lib && Path.GetDirectoryName(Path.GetDirectoryName(psi.FileName)) == Path.GetDirectoryName(lib))
            psi.Environment["LD_LIBRARY_PATH"] = lib;
    }

    public static IEnumerable<string> SystemCandidates()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir.Trim('"'), ExeName);
            if (File.Exists(candidate)) yield return candidate;
        }
        foreach (var installed in Installed())
            yield return installed.Path;
    }

    public static IEnumerable<(Version Version, string Path)> Installed()
    {
        var found = new List<(Version, string)>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var pf in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
                Collect(Path.Combine(Environment.GetFolderPath(pf), "PostgreSQL"), "*", found);
        }
        else
        {
            Collect("/usr/lib/postgresql", "*", found);
            Collect("/usr", "pgsql-*", found);
        }
        return found.OrderByDescending(f => f.Item1);
    }

    public static async Task<Version?> ProbeVersionAsync(string exe, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, "--version")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Prepare(psi);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            return proc.ExitCode == 0 ? ParseVersion(output) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static Version? ParseVersion(string text) =>
        VersionPattern().Match(text) is { Success: true } m ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;

    [GeneratedRegex(@"(\d+)\.(\d+)")]
    private static partial Regex VersionPattern();

    private static void Collect(string root, string pattern, List<(Version, string)> found)
    {
        if (root.Length == 0 || !Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, pattern))
            {
                var name = Path.GetFileName(dir).Replace("pgsql-", "");
                if (!Version.TryParse(name.Contains('.') ? name : name + ".0", out var version)) continue;
                var exe = Path.Combine(dir, "bin", ExeName);
                if (File.Exists(exe)) found.Add((version, exe));
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
    }
}

public sealed class PgToolsInstaller(AppPaths paths, ILogger<PgToolsInstaller> log) : IHostedService
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public Task StartAsync(CancellationToken ct) => RefreshAsync(ct);

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task EnsureAsync(CancellationToken ct)
    {
        if (PgTools.Status.Path is { } p && File.Exists(p)) return;
        await RefreshAsync(ct);
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            PgTools.Status = await DetectAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Could not prepare the PostgreSQL client tools");
            PgTools.Status = new(PgToolSource.None, null, null, "Preparing the PostgreSQL tools failed: " + ex.Message);
        }
        finally
        {
            _lock.Release();
        }

        var s = PgTools.Status;
        if (s.Source == PgToolSource.None) log.LogWarning("pg_dumpall: {Message}", s.Message);
        else log.LogInformation("pg_dumpall {Version} ({Source}): {Path}", s.Version, s.Source, s.Path);
    }

    private async Task<PgToolStatus> DetectAsync(CancellationToken ct)
    {
        (string Path, Version Version)? system = null;
        foreach (var candidate in PgTools.SystemCandidates().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await PgTools.ProbeVersionAsync(candidate, ct) is { } v && (system is null || v > system.Value.Version))
                system = (candidate, v);
        }
        PgToolStatus? UseSystem(string note) => system is { } s
            ? new(PgToolSource.System, s.Path, s.Version, $"Installed on this system{note}")
            : null;

        var bundle = FindBundle();
        if (bundle is null)
            return UseSystem("") ?? new(PgToolSource.None, null, null,
                "pg_dumpall is not installed and the bundled PostgreSQL tools are missing");

        if (system is { } sys && sys.Version >= bundle.Value.Version)
            return UseSystem($" (same or newer than the bundled {bundle.Value.Version})")!;

        var dir = Path.Combine(paths.DataDir, "tools", "postgresql-" + bundle.Value.Version);
        var exe = Path.Combine(dir, "bin", PgTools.ExeName);
        try
        {
            if (!IsInstalled(dir, exe, bundle.Value.Archive))
            {
                log.LogInformation("Installing bundled PostgreSQL {Version} client tools into {Dir}", bundle.Value.Version, dir);
                await ExtractAsync(bundle.Value.Archive, dir, ct);
            }
            if (!OperatingSystem.IsWindows()) PgTools.BundledLibDir = Path.Combine(dir, "lib");

            var version = await PgTools.ProbeVersionAsync(exe, ct);
            if (version is null)
                throw new InvalidOperationException($"{exe} did not run");
            RemoveOtherVersions(dir);
            var note = system is { } old ? $" (installed {old.Version} is older)" : "";
            return new(PgToolSource.Bundled, exe, version, $"Bundled with the app{note}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            log.LogError(ex, "Bundled PostgreSQL client could not be used");
            PgTools.BundledLibDir = null;
            return UseSystem(" — the bundled tools could not be used: " + ex.Message)
                ?? new(PgToolSource.None, null, null, "The bundled tools could not be used: " + ex.Message);
        }
    }

    private static (string Archive, Version Version)? FindBundle()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "tools");
        if (!Directory.Exists(dir)) return null;
        return Directory.EnumerateFiles(dir, "postgresql-*.tar.gz")
            .Select(f => (Archive: f, Version: PgTools.ParseVersion(Path.GetFileName(f))))
            .Where(b => b.Version != null)
            .Select(b => (b.Archive, Version: b.Version!))
            .OrderByDescending(b => b.Version)
            .Cast<(string, Version)?>()
            .FirstOrDefault();
    }

    private static bool IsInstalled(string dir, string exe, string archive) =>
        File.Exists(exe) && File.Exists(MarkerPath(dir)) && File.ReadAllText(MarkerPath(dir)) == Stamp(archive);

    private static string MarkerPath(string dir) => Path.Combine(dir, ".installed");

    private static string Stamp(string archive)
    {
        var info = new FileInfo(archive);
        return $"{info.Name} {info.Length} {info.LastWriteTimeUtc:O}";
    }

    private static async Task ExtractAsync(string archive, string dir, CancellationToken ct)
    {
        var temp = dir + ".tmp";
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        Directory.CreateDirectory(temp);
        await using (var file = File.OpenRead(archive))
        await using (var gz = new GZipStream(file, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gz, temp, overwriteFiles: true, ct);

        if (!OperatingSystem.IsWindows())
        {
            foreach (var sub in new[] { "bin", "lib" })
            {
                var d = Path.Combine(temp, sub);
                if (!Directory.Exists(d)) continue;
                foreach (var f in Directory.EnumerateFiles(d))
                    File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }

        await File.WriteAllTextAsync(MarkerPath(temp), Stamp(archive), ct);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.Move(temp, dir);
    }

    private void RemoveOtherVersions(string current)
    {
        foreach (var other in Directory.EnumerateDirectories(Path.GetDirectoryName(current)!, "postgresql-*"))
        {
            if (string.Equals(other, current, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                Directory.Delete(other, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogDebug(ex, "Could not remove old client tools {Dir}", other);
            }
        }
    }
}
