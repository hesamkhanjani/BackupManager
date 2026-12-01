using System.Diagnostics;
using System.IO.Compression;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using BackupManager.Models;

namespace BackupManager.Services;

public sealed class RedisBackupProvider : IBackupProvider
{
    public ServiceType Type => ServiceType.Redis;

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        progress.Report(new("Connecting to Redis…"));
        using var tcp = new TcpClient();
        await using var stream = await ConnectAsync(tcp, c, ct);

        progress.Report(new("Waiting for Redis to prepare the snapshot…"));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("SYNC\r\n"), ct);
        var header = await ReadSyncHeaderAsync(stream, ct);

        long written = 0;
        var sw = Stopwatch.StartNew();
        await using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            if (header.StartsWith("EOF:"))
            {
                var marker = Encoding.ASCII.GetBytes(header[4..]);
                written = await CopyUntilMarkerAsync(stream, gz, marker, n =>
                {
                    if (sw.ElapsedMilliseconds < 500) return;
                    progress.Report(Estimate.Progress("Receiving snapshot", n, hint.LastRawBytes));
                    sw.Restart();
                }, ct);
            }
            else
            {
                var length = long.Parse(header);
                var buffer = new byte[1 << 17];
                while (written < length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - written)), ct);
                    if (n == 0) throw new BackupException("Redis closed the connection during the transfer");
                    await gz.WriteAsync(buffer.AsMemory(0, n), ct);
                    written += n;
                    if (sw.ElapsedMilliseconds < 500) continue;
                    progress.Report(new($"Receiving snapshot: {Fmt.Size(written)} of {Fmt.Size(length)}", written * 100.0 / length));
                    sw.Restart();
                }
            }
        }

        if (written == 0) throw new BackupException("Redis sent an empty snapshot");
        return new BackupResult($"RDB snapshot, {Fmt.Size(written)} uncompressed", null, written, written);
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await using var stream = await ConnectAsync(tcp, c, ct);
        await SendAsync(stream, ct, "INFO", "server");
        var info = await ReadReplyAsync(stream, ct);
        var version = info.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("redis_version:"))?[14..] ?? "?";
        return $"Connected to Redis {version}";
    }

    private static async Task<Stream> ConnectAsync(TcpClient tcp, ServiceConnection c, CancellationToken ct)
    {
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await tcp.ConnectAsync(c.Host, c.Service.Port, timeout.Token);
            }
            catch (SocketException ex)
            {
                throw new BackupException($"Could not connect to Redis: {ex.Message}", ex.ToString());
            }
        }

        Stream stream = tcp.GetStream();
        if (c.Service.UseSsl)
        {
            var ssl = new SslStream(stream, false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = c.Host }, ct);
            stream = ssl;
        }

        if (c.Password.Length > 0)
        {
            if (c.User.Length > 0) await SendAsync(stream, ct, "AUTH", c.User, c.Password);
            else await SendAsync(stream, ct, "AUTH", c.Password);
            await ReadReplyAsync(stream, ct);
        }
        return stream;
    }

    private static async Task SendAsync(Stream stream, CancellationToken ct, params string[] args)
    {
        var sb = new StringBuilder($"*{args.Length}\r\n");
        foreach (var arg in args)
            sb.Append($"${Encoding.UTF8.GetByteCount(arg)}\r\n{arg}\r\n");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
    }

    private static async Task<string> ReadReplyAsync(Stream stream, CancellationToken ct)
    {
        var line = await ReadLineAsync(stream, ct);
        if (line.StartsWith('-')) throw new BackupException($"Redis error: {line[1..]}");
        if (!line.StartsWith('$')) return line[1..];
        var length = int.Parse(line[1..]);
        if (length < 0) return "";
        var data = new byte[length + 2];
        await stream.ReadExactlyAsync(data, ct);
        return Encoding.UTF8.GetString(data, 0, length);
    }

    private static async Task<string> ReadSyncHeaderAsync(Stream stream, CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(stream, ct);
            if (line.Length == 0) continue;
            if (line.StartsWith('-')) throw new BackupException($"Redis refused SYNC: {line[1..]}");
            if (line.StartsWith('$')) return line[1..];
        }
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new BackupException("Redis closed the connection");
            if (one[0] == '\n') break;
            if (one[0] != '\r') bytes.Add(one[0]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    internal static async Task<long> CopyUntilMarkerAsync(Stream source, Stream target, byte[] marker, Action<long> copied, CancellationToken ct)
    {
        var buffer = new byte[(1 << 17) + marker.Length];
        var kept = 0;
        long written = 0;
        while (true)
        {
            var n = await source.ReadAsync(buffer.AsMemory(kept, buffer.Length - kept), ct);
            if (n == 0) throw new BackupException("Redis closed the connection during the transfer");
            var filled = kept + n;
            var end = buffer.AsSpan(0, filled).IndexOf(marker);
            if (end >= 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, end), ct);
                return written + end;
            }
            var safe = Math.Max(0, filled - marker.Length);
            await target.WriteAsync(buffer.AsMemory(0, safe), ct);
            written += safe;
            copied(written);
            kept = filled - safe;
            Array.Copy(buffer, safe, buffer, 0, kept);
        }
    }
}
