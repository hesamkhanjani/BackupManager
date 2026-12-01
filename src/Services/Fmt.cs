using System.Globalization;
using BackupManager.Models;

namespace BackupManager.Services;

public static class Fmt
{
    private static readonly PersianCalendar Persian = new();

    public static TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Local;

    public static void UseTimeZone(string id)
    {
        foreach (var candidate in new[] { id, "Iran Standard Time" })
        {
            try
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(candidate);
                return;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
    }

    private static DateTime Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZone);

    public static string Date(DateTime? utc, bool persian = false, bool seconds = false)
    {
        if (utc is null) return "—";
        var t = Local(utc.Value);
        var time = t.ToString(seconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);
        return persian
            ? $"{Persian.GetYear(t):0000}/{Persian.GetMonth(t):00}/{Persian.GetDayOfMonth(t):00} {time}"
            : $"{t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {time}";
    }

    public static string Gregorian(DateTime? utc) =>
        utc is null ? "" : Local(utc.Value).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string Duration(TimeSpan? d)
    {
        if (d is null) return "—";
        var v = d.Value;
        var text = v.TotalSeconds < 1 ? "0s"
            : v.TotalMinutes < 1 ? $"{v.Seconds}s"
            : v.TotalHours < 1 ? $"{v.Minutes}m {v.Seconds:00}s"
            : $"{(int)v.TotalHours}h {v.Minutes:00}m";
        return $"⁦{text}⁩";
    }

    public static string Size(long? bytes)
    {
        if (bytes is null) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes.Value;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        var text = i == 0
            ? $"{v.ToString("0", CultureInfo.InvariantCulture)} {units[i]}"
            : $"{v.ToString("0.##", CultureInfo.InvariantCulture)} {units[i]}";
        return $"⁦{text}⁩";
    }

    public static string Label(ServiceType t) => ServiceTypes.Get(t).Name;

    public static string StatusClass(RunStatus s) => s switch
    {
        RunStatus.Running => "badge-info",
        RunStatus.Success => "badge-ok",
        RunStatus.Failed => "badge-err",
        _ => "badge-muted",
    };
}
