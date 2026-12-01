using BackupManager.Models;
using BackupManager.Services;

namespace BackupManager.Tests;

public class FmtTests : IDisposable
{
    private readonly TimeZoneInfo _saved = Fmt.TimeZone;

    public FmtTests() => Fmt.TimeZone = TimeZoneInfo.Utc;

    public void Dispose() => Fmt.TimeZone = _saved;

    private static string Plain(string s) => s.Trim('⁦', '⁩');

    private static readonly Loc En = new(Lang.En);
    private static readonly Loc Fa = new(Lang.Fa);

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(13107200L, "12.5 MB")]
    [InlineData(1073741824L, "1 GB")]
    [InlineData(1125899906842624L, "1024 TB")]
    public void Size_picks_the_largest_fitting_unit(long bytes, string expected)
    {
        Assert.Equal(expected, Plain(Fmt.Size(bytes)));
    }

    [Fact]
    public void Size_is_wrapped_in_direction_marks()
    {
        var text = Fmt.Size(5);
        Assert.StartsWith("⁦", text);
        Assert.EndsWith("⁩", text);
    }

    [Fact]
    public void Missing_values_show_a_dash()
    {
        Assert.Equal("—", Fmt.Size(null));
        Assert.Equal("—", Fmt.Duration(null));
        Assert.Equal("—", En.Date(null));
        Assert.Equal("—", Fa.DateSeconds(null));
        Assert.Equal("—", En.Ago(null));
        Assert.Equal("—", Fa.In(null));
        Assert.Equal("", Fmt.Gregorian(null));
    }

    [Theory]
    [InlineData(0.4, "0s")]
    [InlineData(45, "45s")]
    [InlineData(125, "2m 05s")]
    [InlineData(11220, "3h 07m")]
    [InlineData(90000, "25h 00m")]
    public void Duration_is_short(double seconds, string expected)
    {
        Assert.Equal(expected, Plain(Fmt.Duration(TimeSpan.FromSeconds(seconds))));
    }

    [Fact]
    public void Date_follows_the_language()
    {
        var nowruz = new DateTime(2025, 3, 21, 10, 30, 15, DateTimeKind.Utc);
        Assert.Equal("2025-03-21 10:30", En.Date(nowruz));
        Assert.Equal("1404/01/01 10:30", Fa.Date(nowruz));
        Assert.Equal("1404/01/01 10:30:15", Fa.DateSeconds(nowruz));
        Assert.Equal("2025-03-21 10:30:15", Fmt.Gregorian(nowruz));
    }

    [Fact]
    public void Date_is_converted_to_the_display_time_zone()
    {
        Fmt.TimeZone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(3.5), "test", "test");
        Assert.Equal("1404/01/02 00:30", Fa.Date(new DateTime(2025, 3, 21, 21, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void UseTimeZone_finds_tehran()
    {
        Fmt.UseTimeZone("Asia/Tehran");
        Assert.Equal(TimeSpan.FromHours(3.5), Fmt.TimeZone.BaseUtcOffset);
    }

    [Fact]
    public void Ago_describes_the_past()
    {
        var now = DateTime.UtcNow;
        Assert.Equal("just now", En.Ago(now.AddSeconds(-10)));
        Assert.Equal("5 min ago", En.Ago(now.AddMinutes(-5).AddSeconds(-5)));
        Assert.Equal("3 days ago", En.Ago(now.AddDays(-3).AddHours(-1)));
        Assert.Equal("همین الان", Fa.Ago(now.AddSeconds(-10)));
        Assert.Equal("2 ساعت پیش", Fa.Ago(now.AddHours(-2).AddSeconds(-5)));
    }

    [Fact]
    public void In_describes_the_future()
    {
        var now = DateTime.UtcNow;
        Assert.Equal("soon", En.In(now.AddMinutes(-1)));
        Assert.Equal("in 2 h 30 min", En.In(now.AddHours(2).AddMinutes(30).AddSeconds(20)));
        Assert.Equal("کمتر از یک دقیقه دیگر", Fa.In(now.AddSeconds(30)));
        Assert.Equal("2 روز دیگر", Fa.In(now.AddDays(2).AddHours(1)));
    }

    [Fact]
    public void Ago_of_a_future_time_reads_as_in()
    {
        Assert.Equal("in 10 min", En.Ago(DateTime.UtcNow.AddMinutes(10).AddSeconds(20)));
    }

    [Fact]
    public void Labels_and_badges()
    {
        Assert.Equal("PostgreSQL", Fmt.Label(ServiceType.Postgres));
        Assert.Equal("SQL Server", Fmt.Label(ServiceType.SqlServer));
        Assert.Equal("Success", En.Status(RunStatus.Success));
        Assert.Equal("لغو شده", Fa.Status(RunStatus.Cancelled));
        Assert.Equal("آپلود", Fa.Trigger(RunTrigger.Upload));
        Assert.Equal("badge-ok", Fmt.StatusClass(RunStatus.Success));
        Assert.Equal("badge-err", Fmt.StatusClass(RunStatus.Failed));
        Assert.Equal("badge-muted", Fmt.StatusClass(RunStatus.Cancelled));
    }

    [Fact]
    public void Language_comes_from_the_cookie_and_defaults_to_english()
    {
        Assert.Equal(Lang.En, Loc.FromCookie(null));
        Assert.Equal(Lang.En, Loc.FromCookie("xx"));
        Assert.Equal(Lang.Fa, Loc.FromCookie("fa"));
        Assert.Equal("rtl", Fa.Dir);
        Assert.Equal("ltr", En.Dir);
    }
}
