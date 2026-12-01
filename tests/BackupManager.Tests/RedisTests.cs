using System.Text;
using BackupManager.Services;

namespace BackupManager.Tests;

public class RedisTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(200_000)]
    public async Task Diskless_transfer_stops_at_the_end_marker(int size)
    {
        var marker = Encoding.ASCII.GetBytes(new string('m', 40));
        var data = new byte[size];
        new Random(1).NextBytes(data);
        var source = new MemoryStream([.. data, .. marker, .. "PING\r\n"u8.ToArray()]);
        var target = new MemoryStream();

        var written = await RedisBackupProvider.CopyUntilMarkerAsync(source, target, marker, _ => { }, CancellationToken.None);

        Assert.Equal(size, written);
        Assert.Equal(data, target.ToArray());
    }

    [Fact]
    public async Task Closed_connection_before_the_marker_fails()
    {
        var marker = Encoding.ASCII.GetBytes(new string('m', 40));
        var source = new MemoryStream(new byte[100]);

        await Assert.ThrowsAsync<BackupException>(() =>
            RedisBackupProvider.CopyUntilMarkerAsync(source, new MemoryStream(), marker, _ => { }, CancellationToken.None));
    }
}
