using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XAU.Services.Spoofer;

namespace XauSpoofCli
{
    /// <summary>
    /// Headless spoofer CLI. Shares PresenceSpoofClient with the GUI app.
    ///
    ///   probe [--title ID]           run one full presence/heartbeat chain, print status+body per URI
    ///                                [--token X | env XAU_XAUTH]  required: the XBL3.0 token to use
    ///                                [--xuid N]                   default: resolve from profile API
    ///   run   --title ID             headless spoof: chain every 300s until Ctrl+C, then DELETE stop
    ///                                [--interval S] heartbeat interval (default 300)
    ///
    /// Examples:
    ///   XauSpoofCli probe --token "XBL3.0 x=..."
    ///   XauSpoofCli probe --title 1285166951 --token "XBL3.0 x=..."
    ///   XauSpoofCli run --title 1285166951 --interval 300 --token "XBL3.0 x=..."
    /// </summary>
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 2;
            }

            string cmd = args[0].ToLowerInvariant();
            string? title = GetOption(args, "--title") ?? PresenceSpoofClient.TitleIdEso;
            string? tokenArg = GetOption(args, "--token") ?? Environment.GetEnvironmentVariable("XAU_XAUTH");
            string? xuidArg = GetOption(args, "--xuid");

            var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            try
            {
                switch (cmd)
                {
                    case "probe": return await CmdProbe(tokenArg, xuidArg, title, cts.Token);
                    case "run": return await CmdRun(tokenArg, xuidArg, title, cts.Token);
                    case "stop": return await CmdStop(tokenArg, xuidArg, cts.Token);
                    default:
                        PrintUsage();
                        return 2;
                }
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("[cancelled]");
                return 130;
            }
        }

        private static async Task<int> CmdProbe(string? tokenArg, string? xuidArg, string title, CancellationToken ct)
        {
            var (client, token, xuid) = await SetupAsync(tokenArg, xuidArg, ct);
            if (token == null || xuid == null) return 1;

            Console.WriteLine($"probe: xuid={xuid} title={title} tokenLen={PresenceSpoofClient.SanitizeXauth(token).Length}");
            var result = await client.RunChainAsync(token, xuid, title, ct);
            foreach (var a in result.Attempts)
            {
                string status = a.Success ? "OK" : $"HTTP {a.StatusCode}{(a.Error.Length > 0 ? " " + a.Error : "")}";
                Console.WriteLine($"{a.Name,-18} {status}");
                Console.WriteLine($"    url:  {a.Url}");
                if (!string.IsNullOrEmpty(a.ResponseBody))
                    Console.WriteLine($"    body: {Trunc(a.ResponseBody, 500)}");
            }
            Console.WriteLine(result.Success ? $"SUCCESS via {result.Winning!.Name}" : "ALL ATTEMPTS FAILED");
            return result.Success ? 0 : 1;
        }

        private static async Task<int> CmdStop(string? tokenArg, string? xuidArg, CancellationToken ct)
        {
            var (client, token, xuid) = await SetupAsync(tokenArg, xuidArg, ct);
            if (token == null || xuid == null) return 1;
            await client.StopAsync(token, xuid, ct);
            Console.WriteLine("stop sent (all presence/heartbeat variants cleared)");
            return 0;
        }

        private static async Task<int> CmdRun(string? tokenArg, string? xuidArg, string title, CancellationToken ct)
        {
            var (client, token, xuid) = await SetupAsync(tokenArg, xuidArg, ct);
            if (token == null || xuid == null) return 1;

            Console.WriteLine($"headless spoof: xuid={xuid} title={title} start={DateTime.Now:HH:mm:ss}");
            var startedUtc = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                // Prefer the store-app token from the Gaming Services auth cache, re-read every
                // heartbeat (records carry their own NotAfter): presence-heartbeat accepts only
                // that token class; the passed --token ticket is the fallback.
                string activeToken = token;
                try
                {
                    var cached = GamingServicesTokenSource.GetSpoofToken(xuid);
                    if (cached != null)
                    {
                        activeToken = cached.AuthorizationHeader;
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} using Gaming Services cache token (expires {cached.ExpiresAt:HH:mm:ss})");
                    }
                    else
                    {
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} no Gaming Services cache token for this account; using the passed token");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} cache read failed ({ex.GetType().Name}); using the passed token");
                }

                var result = await client.RunChainAsync(activeToken, xuid, title, ct);
                if (!result.Success)
                {
                    // One retry with the other token class before giving up: a 403 on the cache
                    // token may still pass with the pasted token and vice versa.
                    string retryToken = ReferenceEquals(activeToken, token) ? TryFreshCacheToken(xuid) ?? activeToken : token;
                    if (retryToken != activeToken)
                    {
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} chain failed on the first token; retrying with the fallback token");
                        result = await client.RunChainAsync(retryToken, xuid, title, ct);
                    }
                }
                if (result.Success)
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} heartbeat OK via {result.Winning!.Name} (next in 300s)");
                }
                else
                {
                    foreach (var a in result.Attempts)
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {a.Name}: HTTP {a.StatusCode} {Trunc(a.ResponseBody, 300)}");
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} chain failed; aborting");
                    break;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(300), ct); }
                catch (OperationCanceledException) { }
            }
            Console.WriteLine($"spoof ended at {DateTime.Now:HH:mm:ss} (ran {(DateTime.UtcNow - startedUtc).TotalMinutes:F1} min); sending stop...");
            // Best-effort stop with both token classes: whichever set the presence must clear it.
            try { await client.StopAsync(token, xuid, CancellationToken.None); } catch { }
            if (token != null)
            {
                string? fresh = TryFreshCacheToken(xuid);
                if (fresh != null && fresh != token)
                    try { await client.StopAsync(fresh, xuid, CancellationToken.None); } catch { }
            }
            Console.WriteLine("stop sent");
            return 0;
        }

        private static string? TryFreshCacheToken(string xuid)
        {
            try { return GamingServicesTokenSource.GetSpoofToken(xuid)?.AuthorizationHeader; }
            catch { return null; }
        }

        private static async Task<(PresenceSpoofClient client, string? token, string? xuid)> SetupAsync(
            string? tokenArg, string? xuidArg, CancellationToken ct)
        {
            var client = new PresenceSpoofClient();
            string token = PresenceSpoofClient.SanitizeXauth(tokenArg);
            string? xuid = xuidArg;

            // No token and no XUID: take the freshest store-app token from the Gaming Services
            // auth cache together with its own xid. This is the same source the GUI app uses.
            if (string.IsNullOrEmpty(token) && string.IsNullOrWhiteSpace(xuid))
            {
                var cached = GamingServicesTokenSource.GetSpoofTokenAnyAccount();
                if (cached == null)
                {
                    Console.WriteLine("ERROR: no --token / XAU_XAUTH, no --xuid, and the Gaming Services cache holds no usable token.");
                    return (client, null, null);
                }
                Console.WriteLine($"using Gaming Services cache token for xid={cached.Xuid} (expires {cached.ExpiresAt:HH:mm:ss})");
                return (client, cached.AuthorizationHeader, cached.Xuid);
            }

            if (string.IsNullOrEmpty(token))
            {
                Console.WriteLine("ERROR: no --token / XAU_XAUTH given. Tokens are never read from the Xbox app's memory; pass one explicitly.");
                return (client, null, null);
            }

            if (string.IsNullOrWhiteSpace(xuid))
            {
                Console.WriteLine("resolving xuid from profile API...");
                xuid = await client.ResolveXuidAsync(token, ct);
                if (string.IsNullOrWhiteSpace(xuid))
                {
                    Console.WriteLine("ERROR: could not resolve XUID (token rejected by profile API?)");
                    return (client, null, null);
                }
                Console.WriteLine($"xuid={xuid}");
            }
            return (client, token, xuid);
        }

        private static string? GetOption(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("usage: XauSpoofCli probe [--title ID] --token T | env XAU_XAUTH [--xuid N] | run --title ID --token T [--interval S]");
        }

        private static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "...";
    }
}
