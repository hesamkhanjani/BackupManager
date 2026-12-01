using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using BackupManager.Models;

namespace BackupManager.Services;

public sealed record BackupResult(string Summary, string? Log, long? RawBytes = null, long? SourceBytes = null);

public readonly record struct BackupProgress(string Text, double? Percent = null);

public sealed record BackupHint(long? LastRawBytes, long? LastSourceBytes);

public sealed class BackupException(string message, string? details = null) : Exception(message)
{
    public string? Details { get; } = details;
}

public sealed record ServiceConnection(BackupService Service, string? Secret)
{
    public string Host => Service.Host.Trim();
    public string User => Service.Username.Trim();
    public string Password => Secret ?? "";
}

public interface IBackupProvider
{
    ServiceType Type { get; }
    Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct);
    Task<string> TestAsync(ServiceConnection c, CancellationToken ct);
}

public static class Estimate
{
    public static long? Expected(BackupHint hint, long? source)
    {
        if (source is > 0 && hint is { LastRawBytes: > 0, LastSourceBytes: > 0 })
            return (long)(source.Value * ((double)hint.LastRawBytes.Value / hint.LastSourceBytes.Value));
        if (hint.LastRawBytes is > 0) return hint.LastRawBytes;
        return source is > 0 ? source : null;
    }

    public static BackupProgress Progress(string action, long done, long? expected) => expected is > 0
        ? new($"{action}: {Fmt.Size(done)} of about {Fmt.Size(Math.Max(done, expected.Value))}", Math.Min(99, done * 100.0 / expected.Value))
        : new($"{action}: {Fmt.Size(done)}");
}

public static class ListText
{
    public static List<string> Split(string? text) =>
        (text ?? "")
            .Split([',', '،', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
}

public static class Cli
{
    public static string ExeName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static string Find(string? configured, params string[] names)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        foreach (var name in names)
        {
            var found = Candidates(ExeName(name)).FirstOrDefault(File.Exists);
            if (found != null) return found;
        }
        return ExeName(names[0]);
    }

    private static IEnumerable<string> Candidates(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return Path.Combine(dir.Trim('"'), exe);

        if (OperatingSystem.IsWindows())
        {
            foreach (var pf in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var root = Environment.GetFolderPath(pf);
                foreach (var pattern in new[] { @"MySQL\*\bin", @"MariaDB*\bin", @"MongoDB\Tools\*\bin", @"MongoDB\Server\*\bin" })
                {
                    foreach (var dir in Glob(root, pattern))
                        yield return Path.Combine(dir, exe);
                }
            }
        }
        else
        {
            foreach (var dir in new[] { "/usr/bin", "/usr/local/bin", "/opt/homebrew/bin" })
                yield return Path.Combine(dir, exe);
        }
    }

    private static IEnumerable<string> Glob(string root, string pattern)
    {
        IEnumerable<string> dirs = [root];
        foreach (var part in pattern.Split('\\'))
        {
            dirs = dirs.SelectMany(d =>
            {
                try
                {
                    return Directory.Exists(d) ? Directory.GetDirectories(d, part).OrderDescending() : Enumerable.Empty<string>();
                }
                catch (IOException)
                {
                    return [];
                }
                catch (UnauthorizedAccessException)
                {
                    return [];
                }
            }).ToList();
        }
        return dirs;
    }

    public static ProcessStartInfo StartInfo(string exe) => new(exe)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };

    public static Process Start(ProcessStartInfo psi, string installHint)
    {
        try
        {
            return Process.Start(psi) ?? throw new BackupException($"Could not start {psi.FileName}");
        }
        catch (Win32Exception ex)
        {
            throw new BackupException($"Tool \"{psi.FileName}\" was not found or cannot run. {installHint}", ex.Message);
        }
    }

    public static async Task<string> VersionAsync(string exe, string installHint, CancellationToken ct)
    {
        var psi = StartInfo(exe);
        psi.ArgumentList.Add("--version");
        using var proc = Start(psi, installHint);
        var output = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return FirstLine(output, exe);
    }

    public static async Task<(long Bytes, string Log)> DumpAsync(
        ProcessStartInfo psi, string installHint, Stream output, bool compress, Func<long, BackupProgress> report,
        IProgress<BackupProgress> progress, CancellationToken ct)
    {
        using var proc = Start(psi, installHint);
        var stderr = new StringBuilder();
        var stderrTask = ReadLimitedAsync(proc.StandardError, stderr);
        await using var kill = ct.Register(() => Kill(proc));

        long bytes = 0;
        var target = compress ? new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true) : output;
        try
        {
            var buffer = new byte[1 << 17];
            var source = proc.StandardOutput.BaseStream;
            var sw = Stopwatch.StartNew();
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, n), ct);
                bytes += n;
                if (sw.ElapsedMilliseconds < 500) continue;
                progress.Report(report(bytes));
                sw.Restart();
            }
        }
        finally
        {
            if (compress) await target.DisposeAsync();
        }

        await proc.WaitForExitAsync(ct);
        await stderrTask;
        ct.ThrowIfCancellationRequested();

        var log = stderr.ToString().Trim();
        var tool = Path.GetFileNameWithoutExtension(psi.FileName);
        if (proc.ExitCode != 0)
            throw new BackupException($"{tool} exited with code {proc.ExitCode}: {FirstLine(log)}", log);
        if (bytes == 0)
            throw new BackupException($"{tool} produced no output", log);
        return (bytes, log);
    }

    public static void Kill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
    }

    public static async Task ReadLimitedAsync(StreamReader reader, StringBuilder sb, int limit = 64_000)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (sb.Length < limit) sb.AppendLine(line);
        }
    }

    public static string FirstLine(string text, string fallback = "unknown error") =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? fallback;

    public static IEnumerable<string> SplitArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) yield break;
        var current = new StringBuilder();
        var quoted = false;
        foreach (var ch in args)
        {
            if (ch == '"') quoted = !quoted;
            else if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (current.Length > 0) yield return current.ToString();
                current.Clear();
            }
            else current.Append(ch);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    public static string WriteSecretFile(string dir, string content)
    {
        var path = Path.Combine(dir, Guid.NewGuid().ToString("n") + ".cnf");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, content);
        }
        else
        {
            using var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            using var writer = new StreamWriter(fs);
            writer.Write(content);
        }
        return path;
    }

    public static void TryDelete(string? path)
    {
        if (path is null) return;
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public static class TarFiles
{
    public static async Task AddAsync(TarWriter tar, string name, Stream source, string tempDir, Action<int> copied, CancellationToken ct)
    {
        var temp = Path.Combine(tempDir, Guid.NewGuid().ToString("n"));
        await using var data = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        var buffer = new byte[1 << 17];
        int n;
        while ((n = await source.ReadAsync(buffer, ct)) > 0)
        {
            await data.WriteAsync(buffer.AsMemory(0, n), ct);
            copied(n);
        }
        data.Position = 0;
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data }, ct);
    }

    public static async Task AddTextAsync(TarWriter tar, string name, string text, CancellationToken ct)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };
        await tar.WriteEntryAsync(entry, ct);
    }
}
