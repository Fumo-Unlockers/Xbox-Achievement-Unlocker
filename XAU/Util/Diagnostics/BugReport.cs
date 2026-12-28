using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace XAU.Util
{
    /// <summary>
    /// Builds a prefilled GitHub bug report URL for the bug_report.yml issue
    /// template. Only version strings are collected: no gamertags, XUIDs,
    /// tokens, or account data of any kind.
    /// </summary>
    public static class BugReport
    {
        private const string NewIssueUrl =
            @"https://github.com/Fumo-Unlockers/Xbox-Achievement-Unlocker/issues/new";

        /// <summary>
        /// Builds the URL. Unknown values render as "unknown" so the reporter
        /// can fill them in by hand in the browser.
        /// </summary>
        public static string BuildUrl(
            string xauVersion,
            string windowsVersion,
            string xboxAppVersion,
            string gamingServicesVersion)
        {
            string description =
                "Environment (prefilled by the tool, versions only):\n" +
                $"- XAU: {xauVersion}\n" +
                $"- Windows: {windowsVersion}\n" +
                $"- Xbox app: {xboxAppVersion}\n" +
                $"- Gaming Services: {gamingServicesVersion}\n\n" +
                "Describe the bug here:\n";

            var query = new Dictionary<string, string?>
            {
                ["template"] = "bug_report.yml",
                // field ids from .github/ISSUE_TEMPLATE/bug_report.yml
                ["XAU-Ver"] = xauVersion,
                ["issue-description"] = description,
            };

            var sb = new System.Text.StringBuilder(NewIssueUrl);
            bool first = true;
            foreach (var kv in query)
            {
                sb.Append(first ? '?' : '&');
                first = false;
                sb.Append(kv.Key);
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(kv.Value ?? "unknown"));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Best-effort environment probe. Spawns one short-lived
        /// powershell.exe (Windows PowerShell, always present on the target
        /// machines) to read the installed MSIX package versions, and reads
        /// the Windows build from the registry. Returns raw version strings
        /// only.
        /// </summary>
        public static (string Windows, string XboxApp, string GamingServices) ProbeEnvironment()
        {
            // The new Xbox app ships as Microsoft.GamingApp; Microsoft.XboxApp
            // is the legacy package name still present on some machines.
            return (WindowsVersion(), GetPackageVersion("Microsoft.GamingApp", "Microsoft.XboxApp"), GetPackageVersion("Microsoft.GamingServices"));
        }

        /// <summary>
        /// Full Windows build number, e.g. "10.0.26100.2894 (24H2)". Falls
        /// back to Environment.OSVersion when the registry keys are missing.
        /// </summary>
        public static string WindowsVersion()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                if (key != null)
                {
                    string build = key.GetValue("CurrentBuildNumber") as string ?? "";
                    object ubrObj = key.GetValue("UBR") ?? 0;
                    string display = key.GetValue("DisplayVersion") as string ?? "";
                    if (!string.IsNullOrEmpty(build))
                    {
                        string ver = $"10.0.{build}.{ubrObj}";
                        return string.IsNullOrEmpty(display) ? ver : $"{ver} ({display})";
                    }
                }
            }
            catch
            {
                // fall through to Environment.OSVersion
            }
            return Environment.OSVersion.Version.ToString();
        }

        /// <summary>
        /// Version of an installed MSIX package by name, or "unknown"
        /// when none of the names resolves. Names are tried in order, so
        /// callers can list a modern name first and a legacy fallback after.
        /// </summary>
        public static string GetPackageVersion(params string[] packageNames)
        {
            if (packageNames == null || packageNames.Length == 0)
                return "unknown";
            // Chained fallback script, in preference order:
            // $v=(Get-AppxPackage -Name 'a').Version; if (-not $v) { $v = (Get-AppxPackage -Name 'b').Version }; $v
            var script = new System.Text.StringBuilder("$v=");
            for (int i = 0; i < packageNames.Length; i++)
            {
                if (i > 0)
                {
                    script.Append("if (-not $v) { $v = ");
                    script.Append($"(Get-AppxPackage -Name '{packageNames[i]}').Version");
                    script.Append(" } ; ");
                }
                else
                {
                    script.Append($"(Get-AppxPackage -Name '{packageNames[i]}').Version ; ");
                }
            }
            script.Append("$v");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -Command \"{script}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(psi);
                if (process == null)
                    return "unknown";
                string output = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit(10000);
                // Accept only something that looks like a version number, so a
                // stray error banner can never end up in the report.
                return Regex.IsMatch(output, @"^\d+(\.\d+)+$") ? output : "unknown";
            }
            catch
            {
                return "unknown";
            }
        }
    }
}
