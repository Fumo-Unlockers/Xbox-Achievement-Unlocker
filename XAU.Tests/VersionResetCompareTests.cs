using XAU.ViewModels.Pages;
using Xunit;

namespace XAU.Tests;

/// <summary>
/// The Documents\XAU cache reset fires when the stored ToolVersion differs from the running
/// assembly version. Old builds wrote display strings ("XAU - 26.12.18.0") into settings.json,
/// so the comparison must parse the version out of either side instead of comparing raw text;
/// a raw-text mismatch wiped the caches on every launch.
/// </summary>
public class VersionResetCompareTests
{
    [Theory]
    [InlineData("26.12.18.0", "26.12.18.0", true)]
    [InlineData("XAU - 26.12.18.0", "26.12.18.0", true)]
    [InlineData("26.12.18", "26.12.18.0", true)]
    [InlineData("26.12.17.0", "26.12.18.0", false)]
    [InlineData("26.12.19.0", "26.12.18.0", false)]
    [InlineData("", "26.12.18.0", false)]
    [InlineData(null, "26.12.18.0", false)]
    [InlineData("garbage", "26.12.18.0", false)]
    public void StoredVersionMatchesCurrent_ParsesVersionTokens(string? stored, string current, bool expected)
    {
        Assert.Equal(expected, HomeViewModel.StoredVersionMatchesCurrent(stored, current));
    }
}
