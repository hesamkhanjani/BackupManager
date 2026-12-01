using BackupManager.Services;
using Microsoft.AspNetCore.DataProtection;

namespace BackupManager.Tests;

public class SecretProtectorTests
{
    private readonly SecretProtector _secrets = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void Protected_value_round_trips_and_hides_the_plain_text()
    {
        var stored = _secrets.Protect("p@ss word");
        Assert.NotNull(stored);
        Assert.DoesNotContain("p@ss", stored);
        Assert.Equal("p@ss word", _secrets.Unprotect(stored));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Empty_values_stay_empty(string? value)
    {
        Assert.Null(_secrets.Protect(value));
        Assert.Null(_secrets.Unprotect(value));
    }

    [Fact]
    public void Another_key_cannot_read_the_value()
    {
        var stored = _secrets.Protect("secret");
        var other = new SecretProtector(new EphemeralDataProtectionProvider());
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => other.Unprotect(stored));
    }
}
