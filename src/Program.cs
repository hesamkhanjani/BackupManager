using BackupManager.Components;
using BackupManager.Models;
using BackupManager.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;

if (args is ["hash-password", var plain, ..])
{
    Console.WriteLine(PasswordHasher.Hash(plain));
    return 0;
}

System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

EnvFile.Load(Directory.GetCurrentDirectory(), AppContext.BaseDirectory);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});
builder.Configuration.AddInMemoryCollection(EnvFile.Overrides());

builder.Host.UseWindowsService(o => o.ServiceName = "BackupManager");
builder.Host.UseSystemd();

builder.Services.Configure<AppOptions>(builder.Configuration.GetSection("App"));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Auth"));

var appOptions = builder.Configuration.GetSection("App").Get<AppOptions>() ?? new AppOptions();
var root = builder.Environment.ContentRootPath;
var dataDir = Path.GetFullPath(appOptions.DataPath, root);
var backupDir = string.IsNullOrWhiteSpace(appOptions.BackupPath)
    ? Path.Combine(dataDir, "backups")
    : Path.GetFullPath(appOptions.BackupPath, root);
Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(backupDir);
builder.Services.AddSingleton(new AppPaths(dataDir, backupDir));
Fmt.UseTimeZone(appOptions.TimeZone);

builder.Services.AddDbContextFactory<AppDbContext>(o =>
    o.UseSqlite($"Data Source={Path.Combine(dataDir, "backupmanager.db")}"));
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")))
    .SetApplicationName("BackupManager");

builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddSingleton<BackupStorage>();
builder.Services.AddSingleton<IBackupProvider, PostgresBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, MinioBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, MySqlBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, MariaDbBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, MongoBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, RedisBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, SqlServerBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, OracleBackupProvider>();
builder.Services.AddSingleton<IBackupProvider, LinuxSnapshotProvider>();
builder.Services.AddSingleton<BackupEngine>();
builder.Services.AddSingleton<PgToolsInstaller>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PgToolsInstaller>());
builder.Services.AddHostedService<BackupScheduler>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/login";
        o.Cookie.Name = "bm_auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
{
    await db.Database.EnsureCreatedAsync();
    await db.UpgradeSchemaAsync();
}

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/api"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapApiEndpoints();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (app.Configuration.GetValue("OpenBrowser", true)
    && Environment.UserInteractive
    && !WindowsServiceHelpers.IsWindowsService()
    && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") != "true"
    && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))))
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses;
        var url = addresses?.FirstOrDefault(a => a.StartsWith("http://")) ?? addresses?.FirstOrDefault();
        if (url is null) return;
        url = url.Replace("://+", "://localhost").Replace("://*", "://localhost")
                 .Replace("://0.0.0.0", "://localhost").Replace("://[::]", "://localhost");
        try
        {
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            else
                System.Diagnostics.Process.Start(OperatingSystem.IsMacOS() ? "open" : "xdg-open", url);
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning("Could not open the browser: {Message}", ex.Message);
        }
    });
}

await app.RunAsync();
return 0;
