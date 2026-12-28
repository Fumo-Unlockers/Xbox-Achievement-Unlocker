using System.Text.RegularExpressions;
using Xunit;
using XAU.Util;

namespace XAU.Tests
{
    public class BugReportTests
    {
        [Fact]
        public void BuildUrl_PointsAtBugTemplate_WithFieldIds()
        {
            string url = BugReport.BuildUrl("26.12.28", "10.0.26100.1 (24H2)", "2512.1001.5.0", "5.0.1.0");

            Assert.StartsWith("https://github.com/Fumo-Unlockers/Xbox-Achievement-Unlocker/issues/new", url);
            Assert.Contains("template=bug_report.yml", url);
            Assert.Contains("XAU-Ver=26.12.28", url);
            Assert.Contains("issue-description=", url);
        }

        [Fact]
        public void BuildUrl_EncodesSpecialCharacters()
        {
            // The parentheses and dots in the Windows string must be escaped
            // so they survive as one query-parameter value.
            string url = BugReport.BuildUrl("1.0", "10.0.1.0 (24H2)", "unknown", "unknown");

            Assert.Contains(Uri.EscapeDataString("10.0.1.0 (24H2)"), url);
            Assert.Contains("Xbox%20app%3A%20unknown", url);
        }

        [Fact]
        public void BuildUrl_KeepsDescriptionTemplateWithVersionsOnly()
        {
            string url = BugReport.BuildUrl("1.0", "10.0.1.0", "2.0", "3.0");

            // No tokens, XUIDs, gamertags, or free-form account data may flow
            // through this URL: the description is a fixed template plus the
            // four version strings.
            Assert.DoesNotContain("token", url, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("xuid", url, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Describe%20the%20bug%20here", url);
        }

        [Fact]
        public void WindowsVersion_LooksLikeABuildNumber()
        {
            string version = BugReport.WindowsVersion();

            Assert.Matches(@"^10\.0\.\d+\.\d+", version);
        }

        [Fact]
        public void GetPackageVersion_ReturnsVersionOrUnknown()
        {
            // Either a real version or the "unknown" sentinel: never an error
            // banner, never empty.
            string version = BugReport.GetPackageVersion("Microsoft.GamingServices");

            Assert.True(version == "unknown" || Regex.IsMatch(version, @"^\d+(\.\d+)+$"));
        }
    }
}
