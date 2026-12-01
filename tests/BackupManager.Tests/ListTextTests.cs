using BackupManager.Services;

namespace BackupManager.Tests;

public class ListTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ,  ; ")]
    public void Nothing_named_means_every_bucket(string? text)
    {
        Assert.Empty(ListText.Split(text));
    }

    [Fact]
    public void Names_are_split_on_commas_semicolons_and_whitespace()
    {
        Assert.Equal(
            ["photos", "docs", "logs", "media", "tmp", "archive"],
            ListText.Split("photos, docs،logs;media  tmp\r\narchive"));
    }

    [Fact]
    public void Repeated_names_are_listed_once_in_their_first_position()
    {
        Assert.Equal(["b", "a"], ListText.Split("b, a, b,a"));
    }

    [Fact]
    public void Names_are_case_sensitive()
    {
        Assert.Equal(["Data", "data"], ListText.Split("Data data"));
    }
}
