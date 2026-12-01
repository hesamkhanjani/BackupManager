using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using BackupManager.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace BackupManager.Services;

public sealed class LinuxSnapshotProvider(ILogger<LinuxSnapshotProvider> logger) : IBackupProvider
{
    public ServiceType Type => ServiceType.Linux;

    public static readonly string[] Excluded =
        ["/proc", "/sys", "/dev", "/run", "/tmp", "/mnt", "/media", "/lost+found", "/var/run", "/var/lock", "/swapfile", "/swap.img"];

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        var paths = Paths(c.Service);
        progress.Report(new("Connecting over SSH…"));
        using var client = await ConnectAsync(c, ct);
        var host = Inspect(c, client);

        progress.Report(new("Checking paths…"));
        var missing = MissingPaths(client, host.Sudo, paths);
        var existing = paths.Except(missing).ToList();
        if (existing.Count == 0)
            throw new BackupException(
                $"None of the paths exist on the server: {string.Join(", ", missing)}",
                string.Join("\n", missing.Select(p => $"{p}: not found")));

        var excludes = Excludes(host.Gnu);
        var targets = string.Join(" ", ExpandRoot(client, host.Sudo, existing).Select(Quote));

        long? source = null;
        var measure = Task.Run(() =>
        {
            var flag = host.Gnu ? "-scb" : "-sck";
            using var du = client.RunCommand($"{host.Sudo}du {flag} {excludes} {targets} 2>/dev/null | tail -n 1 | cut -f1");
            if (!long.TryParse(du.Result.Trim(), out var size)) return (long?)null;
            return host.Gnu ? size : size * 1024;
        }, ct);

        using var cmd = client.CreateCommand($"{host.Sudo}{TarCommand(host, excludes, targets)}");
        cmd.CommandTimeout = Timeout.InfiniteTimeSpan;
        var execution = cmd.ExecuteAsync(ct);

        long raw = 0;
        var sw = Stopwatch.StartNew();
        var buffer = new byte[1 << 17];
        await using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            int n;
            while ((n = await cmd.OutputStream.ReadAsync(buffer, ct)) > 0)
            {
                await gzip.WriteAsync(buffer.AsMemory(0, n), ct);
                raw += n;
                if (sw.ElapsedMilliseconds < 500) continue;
                sw.Restart();
                if (measure.IsCompletedSuccessfully) source = measure.Result;
                progress.Report(Estimate.Progress("Archiving", raw, Estimate.Expected(hint, source)));
            }
        }
        await execution;
        ct.ThrowIfCancellationRequested();

        var log = CleanLog(cmd.Error);
        var exit = cmd.ExitStatus ?? -1;
        if (raw == 0)
            throw new BackupException(log.Length > 0 ? $"tar produced no output: {Cli.FirstLine(log)}" : "tar produced no output", log);
        if (exit is not (0 or 1))
            throw new BackupException($"tar exited with code {exit}: {Cli.FirstLine(log)}", log);

        source ??= measure.IsCompletedSuccessfully ? measure.Result : null;
        var notes = new List<string>();
        if (missing.Count > 0) notes.Add($"not found: {string.Join(", ", missing)}");
        var denied = CountDenied(log);
        if (denied > 0) notes.Add($"{denied} skipped (permission denied)");
        var details = string.Join("\n", missing.Select(p => $"{p}: not found").Append(log).Where(l => l.Length > 0));
        var summary = $"Snapshot of {string.Join(", ", existing)}, {Fmt.Size(raw)} uncompressed";
        if (notes.Count > 0) summary += "; " + string.Join("; ", notes);
        return new BackupResult(summary, details.Length > 0 ? details : null, raw, source);
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        var paths = Paths(c.Service);
        using var client = await ConnectAsync(c, ct);
        using var info = client.RunCommand("uname -srm; tar --version 2>&1 | head -n 1");
        if (info.ExitStatus != 0 || info.Result.Length == 0)
            throw new BackupException($"Connected, but tar is not available: {info.Error.Trim()}");
        var host = Inspect(c, client);
        var lines = info.Result.Trim().Replace("\n", " / ");
        var warnings = new List<string>();
        if (c.User != "root" && host.Sudo.Length == 0)
            warnings.Add("passwordless sudo is not available, so only readable files will be saved");
        var missing = MissingPaths(client, host.Sudo, paths);
        if (missing.Count == paths.Count)
            throw new BackupException($"Connected ({lines}), but none of the paths exist: {string.Join(", ", missing)}");
        if (missing.Count > 0)
            warnings.Add($"not found: {string.Join(", ", missing)}");
        return warnings.Count == 0 ? $"Connected ({lines})" : $"Connected ({lines}). Warning: {string.Join("; ", warnings)}.";
    }

    public sealed record HostInfo(string Sudo, bool Gnu, bool Acls);

    public static string TarCommand(HostInfo host, string excludes, string targets) => host.Gnu
        ? $"tar --create --file=- --ignore-failed-read --warning=no-file-changed --warning=no-file-removed --warning=no-file-ignored {(host.Acls ? "--acls --xattrs " : "")}{excludes} {targets}"
        : $"tar -cf - {excludes} {targets}";

    public static List<string> ParsePaths(string? text)
    {
        var paths = (text ?? "")
            .Split([',', '،', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Length > 1 ? p.TrimEnd('/') : p)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var relative = paths.Where(p => !p.StartsWith('/')).ToList();
        if (relative.Count > 0)
            throw new BackupException($"Paths must be absolute (start with /): {string.Join(", ", relative)}");
        return paths.Count == 0 ? ["/"] : paths;
    }

    public static int CountDenied(string log) =>
        log.Split('\n').Count(l => l.Contains("Permission denied", StringComparison.OrdinalIgnoreCase));

    public static string CleanLog(string log) => string.Join("\n", log
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(l => !l.Contains("Removing leading", StringComparison.Ordinal)
                    && !l.EndsWith("socket ignored", StringComparison.Ordinal)));

    private static List<string> Paths(BackupService s) => ParsePaths(s.Items);

    public static string Excludes(bool gnu) => string.Join(" ", Excluded
        .Where(e => gnu || e.Count(ch => ch == '/') > 1)
        .Select(e => "--exclude=" + Quote(gnu ? e : e.TrimStart('/'))));

    public static List<string> RootTargets(IEnumerable<string> topLevel) => topLevel
        .Select(n => n.Trim())
        .Where(n => n.Length > 0 && n is not ("." or ".."))
        .Select(n => "/" + n)
        .Where(p => !Excluded.Contains(p, StringComparer.Ordinal))
        .Order(StringComparer.Ordinal)
        .ToList();

    private static List<string> ExpandRoot(SshClient client, string sudo, List<string> paths)
    {
        if (!paths.Contains("/")) return paths;
        using var ls = client.RunCommand($"{sudo}ls -A /");
        var top = RootTargets(ls.Result.Split('\n'));
        if (top.Count == 0) return paths;
        return top.Concat(paths.Where(p => p != "/" && !top.Any(t => p == t || p.StartsWith(t + "/", StringComparison.Ordinal)))).ToList();
    }

    private static HostInfo Inspect(ServiceConnection c, SshClient client)
    {
        var sudo = "";
        if (c.User != "root")
        {
            using var check = client.RunCommand("sudo -n true 2>/dev/null");
            if (check.ExitStatus == 0) sudo = "sudo -n ";
        }
        using var probe = client.RunCommand("tar --version 2>&1 | head -n 1; tar --help 2>/dev/null | grep -c -- '--acls'");
        var output = probe.Result;
        var gnu = output.Contains("GNU", StringComparison.OrdinalIgnoreCase);
        var acls = gnu && output.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() is { } count && count != "0" && int.TryParse(count, out _);
        return new HostInfo(sudo, gnu, acls);
    }

    private static List<string> MissingPaths(SshClient client, string sudo, List<string> paths)
    {
        var script = string.Join("; ", paths.Select(p => $"[ -e {Quote(p)} ] || [ -L {Quote(p)} ] || echo {Quote(p)}"));
        using var check = client.RunCommand($"{sudo}sh -c {Quote(script)}");
        var missing = check.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        return paths.Where(missing.Contains).ToList();
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private async Task<SshClient> ConnectAsync(ServiceConnection c, CancellationToken ct)
    {
        AuthenticationMethod auth;
        if (c.Password.TrimStart().StartsWith("-----BEGIN"))
        {
            PrivateKeyFile key;
            try
            {
                key = new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(c.Password.Trim().Replace("\r\n", "\n") + "\n")));
            }
            catch (Exception ex)
            {
                throw new BackupException($"The private key could not be read ({ex.Message}). Keys protected by a passphrase are not supported.", ex.ToString());
            }
            auth = new PrivateKeyAuthenticationMethod(c.User, key);
        }
        else
        {
            auth = new PasswordAuthenticationMethod(c.User, c.Password);
        }
        var info = new Renci.SshNet.ConnectionInfo(c.Host, c.Service.Port, c.User, auth) { Timeout = TimeSpan.FromSeconds(15) };
        var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        try
        {
            await client.ConnectAsync(ct);
            return client;
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException)
        {
            client.Dispose();
            logger.LogInformation("SSH connection to {Host} failed: {Error}", c.Host, ex.Message);
            throw new BackupException($"SSH connection failed: {ex.Message}", ex.ToString());
        }
    }
}
