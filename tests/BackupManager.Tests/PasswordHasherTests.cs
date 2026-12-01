using BackupManager.Services;

namespace BackupManager.Tests;

public class PasswordHasherTests
{
    [Fact]
    public void Verify_accepts_the_password_that_was_hashed()
    {
        var hash = PasswordHasher.Hash("s3cret! رمز");
        Assert.True(PasswordHasher.Verify("s3cret! رمز", hash));
    }

    [Fact]
    public void Verify_rejects_another_password()
    {
        var hash = PasswordHasher.Hash("correct");
        Assert.False(PasswordHasher.Verify("Correct", hash));
        Assert.False(PasswordHasher.Verify("", hash));
    }

    [Fact]
    public void Hash_uses_a_new_salt_every_time()
    {
        Assert.NotEqual(PasswordHasher.Hash("same"), PasswordHasher.Hash("same"));
    }

    [Fact]
    public void Hash_has_scheme_iterations_salt_and_hash()
    {
        var parts = PasswordHasher.Hash("x").Split('$');
        Assert.Equal(4, parts.Length);
        Assert.Equal("PBKDF2-SHA256", parts[0]);
        Assert.True(int.Parse(parts[1]) >= 100_000);
        Assert.Equal(16, Convert.FromBase64String(parts[2]).Length);
        Assert.Equal(32, Convert.FromBase64String(parts[3]).Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain-text")]
    [InlineData("PBKDF2-SHA256$1000$only-three")]
    [InlineData("MD5$1000$AAAA$AAAA")]
    [InlineData("PBKDF2-SHA256$many$AAAA$AAAA")]
    [InlineData("PBKDF2-SHA256$1000$not base64!$AAAA")]
    public void Verify_rejects_malformed_stored_values(string stored)
    {
        Assert.False(PasswordHasher.Verify("x", stored));
    }
}
