using System.Security.Cryptography;
using System.Text.RegularExpressions;
using BackupManager.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace BackupManager.Services;

public static partial class ApiEndpoints
{
    public static void MapApiEndpoints(this WebApplication app)
    {
        app.MapPost("/account/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("~/login");
        });

        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/backups/{id:int}/download", DownloadAsync);
        api.MapPost("/services/{id:int}/upload", UploadAsync).DisableAntiforgery();

        app.MapGet("/lang/{code}", (string code, string? returnUrl, HttpContext ctx) =>
        {
            var lang = code == "fa" ? "fa" : "en";
            ctx.Response.Cookies.Append(Loc.CookieName, lang, new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                HttpOnly = true,
            });
            var target = returnUrl is { Length: > 0 } url && url.StartsWith('/') && !url.StartsWith("//") ? url : "/";
            return Results.LocalRedirect(target);
        });
    }

    private static async Task<IResult> DownloadAsync(int id, IDbContextFactory<AppDbContext> dbFactory, BackupStorage storage)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var run = await db.Runs.FindAsync(id);
        if (run is not { IsAvailable: true }) return Results.NotFound();
        var path = storage.FilePath(run.ServiceId, run.FileName!);
        if (!File.Exists(path)) return Results.NotFound();
        return Results.File(path, "application/octet-stream", run.FileName, enableRangeProcessing: true);
    }

    private static async Task<IResult> UploadAsync(
        int id, HttpContext ctx, IDbContextFactory<AppDbContext> dbFactory, BackupStorage storage, BackupEngine engine)
    {
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = null;

        await using var db = await dbFactory.CreateDbContextAsync();
        var service = await db.Services.FindAsync(id);
        if (service is null) return Results.NotFound(new { error = "Service not found" });

        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType)
            || HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
            return Results.BadRequest(new { error = "Invalid multipart request" });

        var ct = ctx.RequestAborted;
        var reader = new MultipartReader(boundary, ctx.Request.Body);
        string? note = null;
        BackupRun? run = null;

        while (await reader.ReadNextSectionAsync(ct) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)) continue;

            if (!disposition.IsFileDisposition())
            {
                if (disposition.Name.Value == "note")
                {
                    using var sr = new StreamReader(section.Body);
                    note = (await sr.ReadToEndAsync(ct)).Trim();
                }
                continue;
            }
            if (run != null) continue;

            var original = Path.GetFileName(HeaderUtilities.RemoveQuotes(
                disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? "upload.bin");
            var started = DateTime.UtcNow;
            var fileName = BackupStorage.BuildFileName(service, started, ExtensionOf(original), "upload");
            var path = storage.FilePath(service.Id, fileName);
            Directory.CreateDirectory(storage.ServiceDir(service.Id));
            var partial = path + ".partial";

            long size = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                await using (var fs = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                {
                    var buffer = new byte[1 << 17];
                    int n;
                    while ((n = await section.Body.ReadAsync(buffer, ct)) > 0)
                    {
                        hash.AppendData(buffer, 0, n);
                        await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                        size += n;
                    }
                }
                File.Move(partial, path);
            }
            catch
            {
                File.Delete(partial);
                throw;
            }

            run = new BackupRun
            {
                ServiceId = service.Id,
                Status = RunStatus.Success,
                Trigger = RunTrigger.Upload,
                StartedAt = started,
                FinishedAt = DateTime.UtcNow,
                FileName = fileName,
                OriginalFileName = original,
                SizeBytes = size,
                Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset()),
            };
        }

        if (run is null) return Results.BadRequest(new { error = "No file was sent" });
        if (run.SizeBytes == 0)
        {
            File.Delete(storage.FilePath(run.ServiceId, run.FileName!));
            return Results.BadRequest(new { error = "The file is empty" });
        }

        run.Message = string.IsNullOrWhiteSpace(note) ? $"Manual upload ({run.OriginalFileName})" : note;
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        engine.NotifyChanged();
        return Results.Ok(new { id = run.Id, fileName = run.FileName, size = run.SizeBytes });
    }

    private static string ExtensionOf(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        foreach (var multi in new[] { ".sql.gz", ".tar.gz", ".dump.gz", ".archive.gz", ".rdb.gz", ".sql.zst", ".tar.zst" })
            if (lower.EndsWith(multi)) return multi;
        var ext = Path.GetExtension(lower);
        return SafeExtension().IsMatch(ext) ? ext : ".bin";
    }

    [GeneratedRegex(@"^\.[a-z0-9]{1,10}$")]
    private static partial Regex SafeExtension();
}
