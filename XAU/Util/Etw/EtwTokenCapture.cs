using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using XAU.Util.Logging;
using XAU.ViewModels.Pages;

namespace XAU.Util.Etw
{
    static class EtwTokenCapture
    {
        private static readonly string EtwSessionName = "XAU_EventsTokenCapture";
        private static readonly string EtwTempDir = Path.Combine(Path.GetTempPath(), "XAU_ETW");
        private static readonly string EtwEtlPath = Path.Combine(EtwTempDir, "capture.etl");

        private static readonly Regex TicketHeaderRegex = new Regex(
            @"""(\d{5,12})""\s*=\s*""(x:XBL3\.0 x=[^""]{100,})""",
            RegexOptions.Compiled);
        private static readonly Regex BareTokenRegex = new Regex(
            @"XBL3\.0 x=[\w;+/=\-\.]{100,}",
            RegexOptions.Compiled);
        private static readonly Regex OneCollectorUrlRegex = new Regex(
            @"v20\.events\.data\.microsoft\.com|OneCollector",
            RegexOptions.Compiled);

        /// <summary>
        /// One-shot: start trace, wait, stop, extract. Returns every distinct token
        /// candidate, highest score first (no cleanup; caller referees and cleans up).
        /// </summary>
        public static async Task<List<string>> CaptureCandidates(int captureSeconds)
        {
            HomeViewModel.EventsLog($"Starting ETW capture for {captureSeconds}s...");
            Cleanup();
            string method = Start();
            if (method == null)
            {
                HomeViewModel.EventsLog("Failed to start ETW trace (not running as admin?)");
                DiagLog.Write("[SPOOF] ETW trace failed to start - XAU must run as admin for netsh/logman");
                return new List<string>();
            }
            HomeViewModel.EventsLog($"ETW started via {method}");
            DiagLog.Write($"[SPOOF] ETW trace started via {method}, capturing {captureSeconds}s");
            await Task.Delay(captureSeconds * 1000);
            Stop(method);
            await Task.Delay(2000); // flush
            var candidates = ExtractTokenCandidates();
            DiagLog.Write($"[SPOOF] ETW capture finished: {candidates.Count} token candidate(s)");
            CleanupFiles();
            return candidates;
        }

        /// <summary>
        /// One-shot like <see cref="Capture"/>, but returns every candidate sorted by score
        /// so the caller can party-verify each one instead of trusting the scorer's winner.
        /// </summary>
        public static List<string> CaptureAll(int captureSeconds)
        {
            HomeViewModel.EventsLog($"Starting ETW capture for {captureSeconds}s...");

            Cleanup();

            string method = Start();
            if (method == null)
            {
                HomeViewModel.EventsLog("Failed to start ETW trace (not running as admin?)");
                return new List<string>();
            }
            HomeViewModel.EventsLog($"ETW started via {method}");

            Thread.Sleep(captureSeconds * 1000);

            Stop(method);

            // Give it a moment to flush
            Thread.Sleep(2000);

            var tokens = ExtractTokenCandidates();

            CleanupFiles();

            return tokens;
        }

        public static string Capture(int captureSeconds)
        {
            HomeViewModel.EventsLog($"Starting ETW capture for {captureSeconds}s...");

            Cleanup();

            string method = Start();
            if (method == null)
            {
                HomeViewModel.EventsLog("Failed to start ETW trace (not running as admin?)");
                return null;
            }
            HomeViewModel.EventsLog($"ETW started via {method}");

            Thread.Sleep(captureSeconds * 1000);

            Stop(method);

            // Give it a moment to flush
            Thread.Sleep(2000);

            string token = ExtractTokens();

            CleanupFiles();

            return token;
        }

        public static void Cleanup()
        {
            try { RunShellCommand("netsh", "trace stop", 15000); } catch { }
            try { RunShellCommand("logman", $"stop {EtwSessionName} -ets", 10000); } catch { }
        }

        public static string Start()
        {
            Directory.CreateDirectory(EtwTempDir);

            // Try netsh trace (captures most HTTP traffic including WinHTTP)
            var (code, stdout, stderr) = RunShellCommand("netsh",
                $"trace start scenario=InternetClient_dbg capture=no tracefile=\"{EtwEtlPath}\" maxsize=256 overwrite=yes report=disabled",
                15000);
            HomeViewModel.EventsLog($"netsh trace start: exit={code}, stdout={stdout.Trim()}, stderr={stderr.Trim()}");
            if (code == 0)
                return "netsh";

            // Try logman with WinHttp provider
            (code, stdout, stderr) = RunShellCommand("logman",
                $"start {EtwSessionName} -p Microsoft-Windows-WinHttp 0xFFFFFFFF 0xFF -o \"{EtwEtlPath}\" -ets",
                10000);
            HomeViewModel.EventsLog($"logman WinHttp: exit={code}, stdout={stdout.Trim()}, stderr={stderr.Trim()}");
            if (code == 0)
                return "logman-winhttp";

            // Try logman with WinINet provider
            (code, stdout, stderr) = RunShellCommand("logman",
                $"start {EtwSessionName} -p Microsoft-Windows-WinINet 0xFFFFFFFF 0xFF -o \"{EtwEtlPath}\" -ets",
                10000);
            HomeViewModel.EventsLog($"logman WinINet: exit={code}, stdout={stdout.Trim()}, stderr={stderr.Trim()}");
            if (code == 0)
                return "logman-wininet";

            HomeViewModel.EventsLog("All ETW start methods failed");
            return null;
        }

        public static void Stop(string method)
        {
            if (method == "netsh")
            {
                var (code, _, _) = RunShellCommand("netsh", "trace stop", 30000);
                HomeViewModel.EventsLog($"netsh trace stop: exit={code}");
            }
            else if (method != null)
            {
                var (code, _, _) = RunShellCommand("logman", $"stop {EtwSessionName} -ets", 15000);
                HomeViewModel.EventsLog($"logman stop: exit={code}");
            }
        }

        public static List<string> ExtractTokenCandidates()
        {
            if (!File.Exists(EtwEtlPath))
            {
                HomeViewModel.EventsLog("ETL file not found");
                return new List<string>();
            }

            var fileSize = new FileInfo(EtwEtlPath).Length;
            HomeViewModel.EventsLog($"ETL file size: {fileSize / 1024}KB");

            const int chunkSize = 64 * 1024 * 1024; // 64MB
            const int overlap = 8 * 1024; // 8KB overlap
            var candidates = new List<(string token, int score)>();

            int totalXblHits = 0;

            using (var fs = new FileStream(EtwEtlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] buffer = new byte[chunkSize + overlap];
                long position = 0;
                int chunkNum = 0;

                while (position < fs.Length)
                {
                    fs.Position = position;
                    int bytesRead = fs.Read(buffer, 0, buffer.Length);
                    if (bytesRead == 0) break;

                    // Work directly from buffer (avoid extra copy)
                    string ascii = Encoding.ASCII.GetString(buffer, 0, bytesRead);

                    // Diagnostic: count raw "XBL3.0" occurrences
                    int xblCount = 0;
                    int searchIdx = 0;
                    while ((searchIdx = ascii.IndexOf("XBL3.0", searchIdx, StringComparison.Ordinal)) >= 0)
                    {
                        xblCount++;
                        searchIdx += 6;
                    }
                    totalXblHits += xblCount;
                    HomeViewModel.EventsLog($"Chunk {chunkNum}: {bytesRead / 1024}KB, XBL3.0 hits={xblCount}, regex searching...");

                    SearchForTokens(ascii, candidates);

                    // UTF-16 → strip null bytes to get ASCII
                    string stripped = StripNullBytes(buffer, bytesRead);
                    SearchForTokens(stripped, candidates);

                    HomeViewModel.EventsLog($"Chunk {chunkNum}: candidates so far={candidates.Count}");

                    position += chunkSize;
                    chunkNum++;
                }
            }

            HomeViewModel.EventsLog($"Total XBL3.0 hits across all chunks: {totalXblHits}");

            // Diagnostics: did we capture ANY Xbox API traffic at all?
            int xboxHits = 0;
            {
                using var fs3 = new FileStream(EtwEtlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buf3 = new byte[64 * 1024 * 1024];
                long pos3 = 0;
                while (pos3 < fs3.Length)
                {
                    fs3.Position = pos3;
                    int n3 = fs3.Read(buf3, 0, buf3.Length);
                    if (n3 == 0) break;
                    string ascii3 = Encoding.ASCII.GetString(buf3, 0, n3);
                    string utf163 = StripNullBytes(buf3, n3);
                    xboxHits += CountOccurrences(ascii3, "xboxlive.com") + CountOccurrences(utf163, "xboxlive.com");
                    pos3 += buf3.Length - 8192;
                }
            }
            DiagLog.Write($"[SPOOF] ETW scan: xboxlive.com hits={xboxHits}, XBL3.0 hits={totalXblHits}");

            if (candidates.Count == 0)
            {
                // Dump masked context around each raw XBL3.0 hit so we can see why
                // CleanToken rejected them (truncation, prefix, spacing, encoding).
                if (totalXblHits > 0)
                {
                    using var fsD = new FileStream(EtwEtlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    byte[] bufD = new byte[64 * 1024 * 1024];
                    long posD = 0;
                    int dumped = 0;
                    while (posD < fsD.Length && dumped < 3)
                    {
                        fsD.Position = posD;
                        int nD = fsD.Read(bufD, 0, bufD.Length);
                        if (nD == 0) break;
                        string asciiD = Encoding.ASCII.GetString(bufD, 0, nD);
                        foreach (var enc in new[] { asciiD, StripNullBytes(bufD, nD) })
                        {
                            int idxD = 0;
                            while ((idxD = enc.IndexOf("XBL3.0", idxD, StringComparison.Ordinal)) >= 0 && dumped < 3)
                            {
                                int start = Math.Max(0, idxD - 30);
                                int len = Math.Min(150, enc.Length - start);
                                string ctx = enc.Substring(start, len);
                                // Keep only the pre-token context; the capture
                                // window can land inside the token body, so
                                // every char after the marker is masked.
                                string masked = ctx[..25] + "...[token masked]";
                                DiagLog.Write($"[SPOOF] XBL3.0 hit context: {masked.Replace("\r", " ").Replace("\n", " ")}");
                                dumped++;
                                idxD += 6;
                            }
                            if (dumped >= 3) break;
                        }
                        posD += bufD.Length - 8192;
                    }
                }
                HomeViewModel.EventsLog($"No regex candidates found (XBL3.0 hits={totalXblHits}). Trying IndexOf fallback...");

                // Fallback: re-read and use IndexOf to extract tokens directly
                if (totalXblHits > 0)
                {
                    using var fs2 = new FileStream(EtwEtlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    byte[] allBytes = new byte[fs2.Length];
                    fs2.Read(allBytes, 0, allBytes.Length);
                    string stripped = StripNullBytes(allBytes, allBytes.Length);

                    string marker = "x:XBL3.0 x=";
                    int idx = 0;
                    int found = 0;
                    while ((idx = stripped.IndexOf(marker, idx, StringComparison.Ordinal)) >= 0)
                    {
                        // Extract up to 4000 chars from this position
                        int maxLen = Math.Min(4000, stripped.Length - idx);
                        string raw = stripped.Substring(idx, maxLen);
                        string token = CleanToken(raw);
                        if (token != null)
                        {
                            int score = ScoreCandidate(stripped, idx, token, null);
                            candidates.Add((token, score));
                            found++;
                            HomeViewModel.EventsLog($"IndexOf fallback found token: len={token.Length}, score={score}");
                        }
                        else
                        {
                            // Log why CleanToken rejected it
                            int endSnip = Math.Min(80, raw.Length);
                            HomeViewModel.EventsLog($"IndexOf hit rejected by CleanToken at pos={idx}, start: {raw.Substring(0, endSnip)}");
                        }
                        idx += marker.Length;
                    }
                    HomeViewModel.EventsLog($"IndexOf fallback: {found} tokens from {totalXblHits} XBL3.0 hits");
                }

                if (candidates.Count == 0)
                {
                    HomeViewModel.EventsLog("No token candidates found in ETL");
                    return new List<string>();
                }
            }

            // Sort by score descending
            candidates.Sort((a, b) => b.score.CompareTo(a.score));

            HomeViewModel.EventsLog($"Found {candidates.Count} candidate(s); party histogram:");
            foreach (var group in candidates
                         .Select(c => DescribeJweHeader(c.token))
                         .GroupBy(d => d)
                         .OrderByDescending(g => g.Count()))
            {
                HomeViewModel.EventsLog($"  x{group.Count()}: {group.Key}");
            }

            return candidates.Select(c => c.token).Distinct().ToList();
        }

        /// <summary>
        /// Masked description of a token's JWE header (x5t cert thumbprint, cty, alg) for the
        /// capture diagnostics: per-candidate party evidence. The token's user hash is NOT
        /// logged; only the first 4 characters of the public certificate thumbprint are, which
        /// identifies the relying party without exposing anything account-specific.
        /// </summary>
        internal static string DescribeJweHeader(string token)
        {
            try
            {
                int semi = token.IndexOf(';');
                if (semi < 0) return "no-jwe";
                string jwe = token[(semi + 1)..];
                string[] parts = jwe.Split('.');
                if (parts.Length < 5) return $"jwe-segments={parts.Length}";
                string headerJson = System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(parts[0].Replace('-', '+').Replace('_', '/').PadRight(
                        parts[0].Length + (4 - parts[0].Length % 4) % 4, '=')));
                var header = Newtonsoft.Json.Linq.JObject.Parse(headerJson);
                string x5t = header.Value<string>("x5t") ?? "?";
                string cty = header.Value<string>("cty") ?? "-";
                string alg = header.Value<string>("alg") ?? "-";
                return $"x5t={(x5t.Length > 4 ? x5t[..4] + "..." : x5t)}, cty={cty}, alg={alg}";
            }
            catch
            {
                return "jwe-header-unreadable";
            }
        }

        public static string ExtractTokens()
        {
            var tokens = ExtractTokenCandidates();
            if (tokens.Count == 0)
                return null;
            HomeViewModel.EventsLog($"Returning top candidate: len={tokens[0].Length}");
            return tokens[0];
        }

        public static void CleanupFiles()
        {
            try
            {
                if (Directory.Exists(EtwTempDir))
                {
                    foreach (var file in Directory.GetFiles(EtwTempDir))
                    {
                        try { File.Delete(file); } catch { }
                    }
                    try { Directory.Delete(EtwTempDir, true); } catch { }
                }
            }
            catch (Exception ex)
            {
                HomeViewModel.EventsLog($"Cleanup error: {ex.Message}");
            }
        }

        private static (int exitCode, string stdout, string stderr) RunShellCommand(string fileName, string args, int timeoutMs = 30000)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = Process.Start(psi);
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(timeoutMs);
                return (proc.ExitCode, stdout, stderr);
            }
            catch (Exception ex)
            {
                return (-1, "", ex.Message);
            }
        }

        private static void SearchForTokens(string text, List<(string token, int score)> candidates)
        {
            // Search with ticket header pattern (has title ID context)
            foreach (Match match in TicketHeaderRegex.Matches(text))
            {
                string titleId = match.Groups[1].Value;
                string token = CleanToken(match.Groups[2].Value);
                if (token == null) continue;

                int score = ScoreCandidate(text, match.Index, token, titleId);
                candidates.Add((token, score));
            }

            // Search with bare token pattern
            foreach (Match match in BareTokenRegex.Matches(text))
            {
                string token = CleanToken(match.Value);
                if (token == null) continue;

                // Skip if already found via ticket header
                if (candidates.Any(c => c.token == token)) continue;

                int score = ScoreCandidate(text, match.Index, token, null);
                candidates.Add((token, score));
            }
        }

        private static string CleanToken(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;

            // Trim at first non-token character
            int end = raw.Length;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c < 0x20 || c > 0x7E || c == '"' || c == '\'' || c == '<' || c == '>' || c == '{' || c == '}')
                {
                    end = i;
                    break;
                }
            }

            string token = raw.Substring(0, end).TrimEnd();
            // Accept both the Solitaire ticket form ("x:XBL3.0 x=...") and the real
            // HTTP Authorization header form ("XBL3.0 x=<uhs>;<token>").
            if (token.StartsWith("x:XBL3.0 x=", StringComparison.Ordinal))
                token = token[2..];
            if (!token.StartsWith("XBL3.0 x=", StringComparison.Ordinal)) return null;
            if (token.Length < 100) return null;
            if (!token.Contains(';')) return null;

            return token;
        }

        private static int ScoreCandidate(string text, int matchIndex, string token, string titleId)
        {
            int score = 0;

            // OneCollector URL proximity (+5000)
            int searchStart = Math.Max(0, matchIndex - 2000);
            int searchLen = Math.Min(4000, text.Length - searchStart);
            string vicinity = text.Substring(searchStart, searchLen);
            if (OneCollectorUrlRegex.IsMatch(vicinity))
                score += 5000;

            // Has ticket ID context (+2000)
            if (!string.IsNullOrEmpty(titleId))
                score += 2000;

            // Proper x:XBL3.0 prefix (+1000)
            if (token.StartsWith("x:XBL3.0 x="))
                score += 1000;

            // Length bonus (longer tokens are more likely complete)
            score += token.Length / 10;

            return score;
        }

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0, idx = 0;
            while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += needle.Length;
            }
            return count;
        }

        private static string StripNullBytes(byte[] data, int length)
        {
            var sb = new StringBuilder(length / 2);
            for (int i = 0; i < length; i++)
            {
                if (data[i] != 0 && data[i] >= 0x20 && data[i] <= 0x7E)
                    sb.Append((char)data[i]);
            }
            return sb.ToString();
        }
    }
}
