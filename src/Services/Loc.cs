using BackupManager.Models;

namespace BackupManager.Services;

public enum Lang
{
    En,
    Fa,
}

public sealed class Loc(Lang lang)
{
    public const string CookieName = "bm_lang";

    public Lang Lang { get; } = lang;
    public bool IsFa => Lang == Lang.Fa;
    public string Code => IsFa ? "fa" : "en";
    public string Dir => IsFa ? "rtl" : "ltr";

    public static Lang FromCookie(string? value) => value == "fa" ? Lang.Fa : Lang.En;

    public string T(string english, string persian) => IsFa ? persian : english;

    public string Date(DateTime? utc) => Fmt.Date(utc, IsFa);

    public string DateSeconds(DateTime? utc) => Fmt.Date(utc, IsFa, seconds: true);

    public string Ago(DateTime? utc)
    {
        if (utc is null) return "—";
        var d = DateTime.UtcNow - utc.Value;
        if (d < TimeSpan.Zero) return In(utc);
        return Span(d) is { } s ? T($"{s} ago", $"{s} پیش") : T("just now", "همین الان");
    }

    public string In(DateTime? utc)
    {
        if (utc is null) return "—";
        var d = utc.Value - DateTime.UtcNow;
        if (d <= TimeSpan.Zero) return T("soon", "به‌زودی");
        return Span(d) is { } s ? T($"in {s}", $"{s} دیگر") : T("in less than a minute", "کمتر از یک دقیقه دیگر");
    }

    private string? Span(TimeSpan d)
    {
        if (d.TotalMinutes < 1) return null;
        var minutes = (int)d.TotalMinutes;
        if (d.TotalHours < 1) return T($"{minutes} min", $"{minutes} دقیقه");
        var hours = (int)d.TotalHours;
        if (d.TotalDays < 1)
        {
            var m = d.Minutes;
            return m > 0 ? T($"{hours} h {m} min", $"{hours} ساعت و {m} دقیقه") : T($"{hours} h", $"{hours} ساعت");
        }
        var days = (int)d.TotalDays;
        return T(days == 1 ? "1 day" : $"{days} days", $"{days} روز");
    }

    public string Status(RunStatus s) => s switch
    {
        RunStatus.Running => T("Running", "در حال اجرا"),
        RunStatus.Success => T("Success", "موفق"),
        RunStatus.Failed => T("Failed", "ناموفق"),
        RunStatus.Cancelled => T("Cancelled", "لغو شده"),
        _ => s.ToString(),
    };

    public string Trigger(RunTrigger t) => t switch
    {
        RunTrigger.Scheduled => T("Scheduled", "زمان‌بندی"),
        RunTrigger.Manual => T("Manual", "دستی"),
        RunTrigger.Upload => T("Upload", "آپلود"),
        _ => t.ToString(),
    };

    public string TypeDescription(ServiceType type)
    {
        var info = ServiceTypes.Get(type);
        return T(info.English, info.Persian);
    }

    public string StartMessage(StartResult result, string serviceName) => result switch
    {
        StartResult.Started => T($"Backup of \"{serviceName}\" started", $"بکاپ «{serviceName}» شروع شد"),
        StartResult.AlreadyRunning => T("A backup of this service is already running", "بکاپ این سرویس همین الان در حال اجراست"),
        _ => T("Service not found", "سرویس پیدا نشد"),
    };
}
