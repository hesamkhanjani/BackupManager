using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using BackupManager.Models;

namespace BackupManager.Services;

public sealed class MinioBackupProvider(BackupStorage storage) : IBackupProvider
{
    public ServiceType Type => ServiceType.MinIO;

    private const long InMemoryLimit = 32 * 1024 * 1024;

    public async Task<BackupResult> BackupAsync(ServiceConnection c, Stream output, BackupHint hint, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        using var client = CreateClient(c);
        var buckets = await ResolveBucketsAsync(client, c.Service, ct);
        if (buckets.Count == 0) throw new BackupException(NoBuckets);
        var manifest = new List<object>();
        long totalObjects = 0, totalBytes = 0;
        var sw = Stopwatch.StartNew();

        long expectedObjects = 0, expectedBytes = 0;
        foreach (var bucket in buckets)
        {
            await ListAsync(client, bucket.Name, obj =>
            {
                expectedObjects++;
                expectedBytes += obj.Size ?? 0;
                if (sw.ElapsedMilliseconds > 500)
                {
                    progress.Report(new($"Counting objects: {expectedObjects} ({Fmt.Size(expectedBytes)})"));
                    sw.Restart();
                }
                return Task.CompletedTask;
            }, ct);
        }

        long doneObjects = 0, doneBytes = 0;
        string current = "";
        void Report(bool force = false)
        {
            if (!force && sw.ElapsedMilliseconds < 500) return;
            sw.Restart();
            double? percent = expectedBytes > 0 ? doneBytes * 100.0 / expectedBytes
                : expectedObjects > 0 ? doneObjects * 100.0 / expectedObjects
                : null;
            progress.Report(new(
                $"Bucket {current}: {doneObjects} of {expectedObjects} objects, {Fmt.Size(doneBytes)} of {Fmt.Size(Math.Max(doneBytes, expectedBytes))}",
                percent is { } p ? Math.Min(99, p) : null));
        }

        await using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        await using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var bucket in buckets)
            {
                long objects = 0, bytes = 0;
                current = bucket.Name;
                Report(force: true);
                await ListAsync(client, bucket.Name, async obj =>
                {
                    await WriteObjectAsync(client, tar, bucket.Name, obj, n =>
                    {
                        doneBytes += n;
                        Report();
                    }, ct);
                    objects++;
                    doneObjects++;
                    bytes += obj.Size ?? 0;
                    Report();
                }, ct);

                totalObjects += objects;
                totalBytes += bytes;
                manifest.Add(new { bucket = bucket.Name, created = bucket.Created, objects, bytes });
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(
                new { createdAtUtc = DateTime.UtcNow, endpoint = Endpoint(c.Service), buckets = manifest },
                new JsonSerializerOptions { WriteIndented = true });
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "_manifest.json") { DataStream = new MemoryStream(json) };
            await tar.WriteEntryAsync(entry, ct);
        }

        return new BackupResult($"{Count(buckets.Count, "bucket")}, {Count(totalObjects, "object")}, {Fmt.Size(totalBytes)}", null, totalBytes, expectedBytes);
    }

    private const string NoBuckets =
        "The server returned no buckets. Some S3 services do not list buckets for this key; enter the bucket names in the service settings.";

    private static async Task<List<(string Name, DateTime? Created)>> ResolveBucketsAsync(IAmazonS3 client, BackupService s, CancellationToken ct)
    {
        var named = ListText.Split(s.Items);
        if (named.Count > 0) return named.Select(n => (n, (DateTime?)null)).ToList();
        var listed = (await Call(() => client.ListBucketsAsync(ct))).Buckets ?? [];
        return listed.Select(b => (b.BucketName, b.CreationDate)).ToList();
    }

    private static async Task ListAsync(IAmazonS3 client, string bucket, Func<S3Object, Task> each, CancellationToken ct)
    {
        var request = new ListObjectsV2Request { BucketName = bucket };
        ListObjectsV2Response page;
        do
        {
            page = await Call(() => client.ListObjectsV2Async(request, ct));
            foreach (var obj in page.S3Objects ?? [])
                await each(obj);
            request.ContinuationToken = page.NextContinuationToken;
        } while (page.IsTruncated == true);
    }

    private async Task WriteObjectAsync(IAmazonS3 client, TarWriter tar, string bucket, S3Object obj, Action<int> copied, CancellationToken ct)
    {
        var name = $"{bucket}/{obj.Key}";
        if (obj.Key.EndsWith('/') && (obj.Size ?? 0) == 0)
        {
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name), ct);
            return;
        }

        using var response = await Call(() => client.GetObjectAsync(bucket, obj.Key, ct));
        var size = obj.Size ?? response.ContentLength;
        string? tempFile = null;
        Stream data;
        if (size <= InMemoryLimit)
        {
            data = new MemoryStream((int)Math.Max(size, 0));
        }
        else
        {
            tempFile = Path.Combine(storage.TempDir, Guid.NewGuid().ToString("n"));
            data = new FileStream(tempFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        }

        await using (data)
        {
            var buffer = new byte[1 << 17];
            int n;
            while ((n = await response.ResponseStream.ReadAsync(buffer, ct)) > 0)
            {
                await data.WriteAsync(buffer.AsMemory(0, n), ct);
                copied(n);
            }
            data.Position = 0;
            var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data };
            if (obj.LastModified is { } modified) entry.ModificationTime = modified;
            await tar.WriteEntryAsync(entry, ct);
        }
    }

    public async Task<string> TestAsync(ServiceConnection c, CancellationToken ct)
    {
        using var client = CreateClient(c);
        var buckets = await ResolveBucketsAsync(client, c.Service, ct);
        if (buckets.Count == 0) throw new BackupException(NoBuckets);
        if (!string.IsNullOrWhiteSpace(c.Service.Items))
        {
            foreach (var bucket in buckets)
            {
                try
                {
                    await Call(() => client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket.Name, MaxKeys = 1 }, ct));
                }
                catch (BackupException ex)
                {
                    throw new BackupException($"Bucket \"{bucket.Name}\": {ex.Message}", ex.Details);
                }
            }
        }
        var names = string.Join(", ", buckets.Take(8).Select(b => b.Name));
        if (buckets.Count > 8) names += " …";
        return $"Connected, {Count(buckets.Count, "bucket")}: {names}";
    }

    private static string Endpoint(BackupService s) => $"{(s.UseSsl ? "https" : "http")}://{s.Host.Trim()}:{s.Port}";

    private static AmazonS3Client CreateClient(ServiceConnection c)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = Endpoint(c.Service),
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            Timeout = TimeSpan.FromMinutes(10),
            MaxErrorRetry = 3,
        };
        return new AmazonS3Client(new BasicAWSCredentials(c.Service.Username.Trim(), c.Secret ?? ""), config);
    }

    private static async Task<T> Call<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (AmazonServiceException ex) when (ex.StatusCode != 0)
        {
            var reason = ex.StatusCode switch
            {
                System.Net.HttpStatusCode.Forbidden => "Access denied, check the access key, secret key and permissions",
                System.Net.HttpStatusCode.NotFound => "Address or bucket not found",
                _ => Meaningful(ex, outermost: true),
            };
            var code = string.IsNullOrEmpty(ex.ErrorCode) ? "" : $" {ex.ErrorCode}";
            throw new BackupException($"S3 error (HTTP {(int)ex.StatusCode}{code}): {reason}", ex.ToString());
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException)
        {
            throw new BackupException($"Could not connect to S3: {Meaningful(ex, outermost: false)}", ex.ToString());
        }
    }

    private static string Meaningful(Exception ex, bool outermost)
    {
        var messages = new List<string>();
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(e.Message) && !e.Message.StartsWith("Exception of type"))
                messages.Add(e.Message);
        }
        return (outermost ? messages.FirstOrDefault() : messages.LastOrDefault()) ?? ex.GetType().Name;
    }

    private static string Count(long n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
}
