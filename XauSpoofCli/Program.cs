using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using XAU.Services.Spoofer;
using XboxAuthNet.OAuth;
using XboxAuthNet.OAuth.CodeFlow;
using XboxAuthNet.XboxLive;

namespace XauSpoofCli
{
    /// <summary>
    /// Headless spoofer CLI. Shares PresenceSpoofClient with the GUI app.
    ///
    ///   probe [--title ID]           run one full presence/heartbeat chain, print status+body per URI
    ///                                [--token X | env XAU_XAUTH]  optional: the XBL3.0 token to use.
    ///                                With only --xuid, the account's Gaming Services cache token is used.
    ///                                [--xuid N]                   default: resolve from profile API
    ///   run   --title ID             headless spoof: chain every 300s until Ctrl+C, then DELETE stop
    ///                                [--interval S] heartbeat interval (default 300)
    ///   ach   --title ID             print the account's achievement list for the title
    ///                                (XAU_ACH_DEBUG=1 adds the raw achievement JSON per entry)
    ///   fire  --title ID --ach N     build the achievement's event payload, POST it to OneCollector
    ///                                Token classes:
    ///                                --use-oauth-exchange mints the events-party ticket from the
    ///                                saved Microsoft session (Documents\XAU\auth.json, DPAPI)
    ///                                --token X pastes an XBL3.0 ticket
    ///                                default mints from the Gaming Services cache
    ///   stop  [--xuid N]             DELETE all presence/heartbeat variants for the account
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
                    case "ach": return await CmdAchievements(tokenArg, xuidArg, title, cts.Token);
                    case "watch": return await CmdWatchAchievements(tokenArg, xuidArg, title, cts.Token);
                    case "fire": return await CmdFire(args, tokenArg, xuidArg, title, GetOption(args, "--ach"), cts.Token);
                    case "firelive": return await CmdFireLive(tokenArg, xuidArg, title, GetOption(args, "--ach"), cts.Token);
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

        // GET the title's achievement list and print one line per achievement:
        // "OK name" when unlocked, "lock name (progress)" otherwise. Exits 1 when the API
        // rejects the token, so the watch loop can tell a quiet title from a failing one.
        private static async Task<int> CmdAchievements(string? tokenArg, string? xuidArg, string title, CancellationToken ct)
        {
            var (_, token, xuid) = await SetupAsync(tokenArg, xuidArg, ct);
            if (token == null || xuid == null) return 1;
            return await FetchAchievements(token, xuid, title, ct) ? 0 : 1;
        }

        // ach every `interval` seconds; prints a line only for unlocks new since the last
        // poll, so a long watch stays quiet until something actually unlocks.
        private static async Task<int> CmdWatchAchievements(string? tokenArg, string? xuidArg, string title, CancellationToken ct)
        {
            var (_, token, xuid) = await SetupAsync(tokenArg, xuidArg, ct);
            if (token == null || xuid == null) return 1;

            var seen = new HashSet<string>();
            while (!ct.IsCancellationRequested)
            {
                if (!await FetchAchievements(token, xuid, title, ct, seen)) break;
                try { await Task.Delay(TimeSpan.FromSeconds(300), ct); }
                catch (OperationCanceledException) { }
            }
            return 0;
        }

        private static readonly HttpClient Http = new HttpClient();

        private static async Task<bool> FetchAchievements(string token, string xuid, string title, CancellationToken ct, HashSet<string>? seen = null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://achievements.xboxlive.com/users/xuid({xuid})/achievements?titleId={title}&maxItems=100");
            req.Headers.TryAddWithoutValidation("Authorization", token);
            req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "2");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
            try
            {
                var resp = await Http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.StatusCode != System.Net.HttpStatusCode.OK)
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} achievements HTTP {(int)resp.StatusCode}: {Trunc(body, 200)}");
                    return false;
                }
                var arr = Newtonsoft.Json.Linq.JToken.Parse(body)["achievements"] as Newtonsoft.Json.Linq.JArray
                          ?? new Newtonsoft.Json.Linq.JArray();
                foreach (var a in arr)
                {
                    string name = a.Value<string>("name") ?? a["name"]?.Value<string>("en-US") ?? "?";
                    bool unlocked = (a["progressState"]?.ToString() ?? "") == "Achieved";
                    string progress = a["progressState"]?.ToString() ?? "";
                    string? when = a["progression"]?.Value<string>("timeUnlocked");
                    string line = unlocked ? $"UNLOCKED {name} (at {when ?? "?"})" : $"locked  {name} ({progress})";
                    if (seen == null)
                    {
                        Console.WriteLine(line);
                        if (Environment.GetEnvironmentVariable("XAU_ACH_DEBUG") != null)
                            Console.WriteLine(Trunc(a.ToString(), 700));
                    }
                    else if (unlocked && seen.Add(line))
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} NEW {name}");
                }
                if (seen == null) Console.WriteLine($"total={arr.Count}");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} achievements fetch failed: {ex.Message}");
                return false;
            }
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

                string usedToken = activeToken;
                var result = await client.RunChainAsync(activeToken, xuid, title, ct);
                if (!result.Success)
                {
                    // One retry with the other token class before giving up: a 403 on the cache
                    // token may still pass with the pasted token and vice versa.
                    string retryToken = ReferenceEquals(activeToken, token) ? TryFreshCacheToken(xuid) ?? activeToken : token;
                    if (retryToken != activeToken)
                    {
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} chain failed on the first token; retrying with the fallback token");
                        usedToken = retryToken;
                        result = await client.RunChainAsync(retryToken, xuid, title, ct);
                    }
                }
                if (result.Success)
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} heartbeat OK via {result.Winning!.Name} (next in 300s)");
                    await RecordPresenceAsync(usedToken, xuid, title, result.Winning!.Name, ct);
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

        // After each successful heartbeat, read the account's registered presence back from
        // titlehub (titlehistory + presenceDetail decoration) and append it to
        // Documents\XAU\presence-<xuid>.jsonl so the operator can verify what the service
        // actually registered, not just what the heartbeat POST claimed. userpresence's read
        // URIs 404/405 for the store token; titlehub is the read view that answers 200.
        private static async Task RecordPresenceAsync(string token, string xuid, string title, string winningName, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://titlehub.xboxlive.com/users/xuid({xuid})/titles/titlehistory/decoration/presenceDetail?maxItems=3");
                req.Headers.TryAddWithoutValidation("Authorization", token);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
                req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "2");
                using var resp = await Http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                string currentTitle = "?";
                string state = "?";
                try
                {
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(body);
                    var arr = obj["titles"] as Newtonsoft.Json.Linq.JArray;
                    var first = (arr != null && arr.Count > 0) ? arr[0] : null;
                    if (first != null)
                    {
                        currentTitle = first.Value<string>("titleId") ?? "?";
                        var pd = first["presenceDetail"];
                        state = pd?.Value<string>("state") ?? pd?.ToString(Newtonsoft.Json.Formatting.None) ?? "?";
                    }
                }
                catch { }
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string safeXuid = string.Concat(xuid.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
                string path = Path.Combine(dir, "XAU", $"presence-{safeXuid}.jsonl");
                string trimmed = body.Trim();
                string json = (trimmed.StartsWith("{") || trimmed.StartsWith("[")) ? trimmed : Newtonsoft.Json.JsonConvert.ToString(trimmed);
                string record = $"{{\"utc\":\"{DateTime.UtcNow:o}\",\"winning\":\"{winningName}\",\"spoofTitle\":\"{title}\",\"registeredTitle\":\"{currentTitle}\",\"state\":{Newtonsoft.Json.JsonConvert.ToString(state)},\"status\":{(int)resp.StatusCode},\"presenceDetail\":{json}}}";
                File.AppendAllText(path, record + Environment.NewLine);
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} presence read: HTTP {(int)resp.StatusCode} registeredTitle={currentTitle} state={state} -> {path}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} presence read failed: {ex.Message}");
            }
        }

        // fire --ach ID: build the event payload for one achievement the same way the GUI's
        // unlock button does (template + criteria replacements + time/seq/xuid) and POST it
        // to OneCollector with the Gaming Services events token. For live recipe testing.
        private static async Task<int> CmdFire(string[] args, string? tokenArg, string? xuidArg, string title, string? achId, CancellationToken ct)
        {
            // --use-spoof-token reads the presence Xtoken straight from the Gaming Services
            // cache for the pinned account, so SetupAsync's token requirement doesn't apply.
            string? xuid = xuidArg;
            if (args.Contains("--use-spoof-token"))
            {
                if (string.IsNullOrWhiteSpace(xuid)) { Console.WriteLine("fire --use-spoof-token needs --xuid"); return 1; }
            }
            else
            {
                var (_, _, resolved) = await SetupAsync(tokenArg, xuidArg, ct);
                if (resolved == null) return 1;
                xuid = resolved;
            }
            if (string.IsNullOrWhiteSpace(achId))
            {
                Console.WriteLine("fire needs --ach <apiId>");
                return 1;
            }

            // Prefer an explicitly passed token (XAU_XAUTH / --token): the classic pasted
            // XBL3.0 ticket, for A/B-testing against the cache-minted Utoken.
            GamingServicesTokenSource.CachedToken? eventsToken;
            string evtSource;
            if (args.Contains("--use-spoof-token"))
            {
                // Test mode: the Xbox app's own XBL3.0 presence token (the class November's
                // release used as the events token) instead of the cache Utoken.
                eventsToken = GamingServicesTokenSource.GetSpoofToken(xuid);
                evtSource = "Gaming Services presence Xtoken (XBL3.0)";
            }
            else if (!string.IsNullOrWhiteSpace(tokenArg))
            {
                // The classic events token keeps its leading "x:" prefix (x:XBL3.0 x=...;...);
                // SanitizeXauth would strip it, so trim only.
                eventsToken = new GamingServicesTokenSource.CachedToken(tokenArg.Trim(), "", DateTimeOffset.MaxValue);
                evtSource = "passed token";
            }
            else if (args.Contains("--use-oauth-exchange"))
            {
                // The GUI events-worker's token class: silent Microsoft OAuth refresh from the
                // saved session (Documents\XAU\auth.json), then EventTokenExchange into an
                // events-party XSTS ticket. December's proven unlocks used this class; use it
                // to A/B against the cache-minted token when fires are accepted but ignored.
                string authPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "auth.json");
                if (!File.Exists(authPath)) { Console.WriteLine("ERROR: no auth.json (the GUI has never signed in on this machine)"); return 1; }
                // auth.json = optional "XAU1" magic + DPAPI(CurrentUser, entropy "XAU-Auth-v1") + JSON
                byte[] raw = File.ReadAllBytes(authPath);
                string authJson;
                byte[] magic = Encoding.UTF8.GetBytes("XAU1");
                if (raw.Length > magic.Length && raw.AsSpan(0, 4).SequenceEqual(magic))
                    authJson = Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(raw.AsSpan(4).ToArray(), Encoding.UTF8.GetBytes("XAU-Auth-v1"), System.Security.Cryptography.DataProtectionScope.CurrentUser));
                else
                    authJson = Encoding.UTF8.GetString(raw);
                MicrosoftOAuthResponse? saved = JsonConvert.DeserializeObject<MicrosoftOAuthResponse>(authJson);
                if (saved == null || !saved.Validate() || string.IsNullOrEmpty(saved.RefreshToken))
                { Console.WriteLine("ERROR: auth.json holds no usable refresh token"); return 1; }
                var oauthHttp = new HttpClient();
                var apiClient = new CodeFlowLiveApiClient(XboxGameTitles.XboxAppPC, XboxAuthConstants.XboxScope, oauthHttp);
                var builder = new CodeFlowBuilder(apiClient).Build();
                var fresh = await builder.AuthenticateSilently(saved.RefreshToken!);
                var grant = await XAU.Services.EventTokenExchange.ExchangeAsync(oauthHttp, fresh.AccessToken, xuid);
                eventsToken = new GamingServicesTokenSource.CachedToken(grant.AuthorizationHeader, xuid, grant.ExpiresAt);
                evtSource = "OAuth session exchange (EventTokenExchange)";
            }
            else
            {
                eventsToken = await GamingServicesTokenSource.GetEventsTokenAsync(xuid, m => Console.WriteLine(m));
                evtSource = "Gaming Services cache";
            }
            if (eventsToken == null)
            {
                Console.WriteLine("ERROR: no events token (no passed token and no usable cache Utoken)");
                return 1;
            }
            Console.WriteLine($"events token source: {evtSource}");

            string eventsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "Events");
            string template = File.ReadAllText(Path.Combine(eventsDir, $"{title}.json"));
            var data = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(eventsDir, "Data.json")));
            var criteria = data[title]?["Achievements"]?[achId];
            if (criteria == null)
            {
                Console.WriteLine($"ERROR: no criteria for achievement {achId} in Data.json");
                return 1;
            }

            string body = template;
            foreach (var entry in (Newtonsoft.Json.Linq.JObject)criteria)
            {
                var r = entry.Value!;
                string type = r.Value<string>("ReplacementType") ?? "";
                string target = r.Value<string>("Target") ?? "";
                switch (type)
                {
                    case "Replace":
                        body = body.Replace(target, r.Value<string>("Replacement") ?? "");
                        break;
                    case "RangeInt":
                        body = body.Replace(target, new Random().Next(r.Value<int>("Min"), r.Value<int>("Max")).ToString());
                        break;
                    case "RangeFloat":
                        body = body.Replace(target, ((float)(new Random().NextDouble() * (r.Value<float>("Max") - r.Value<float>("Min")) + r.Value<float>("Min"))).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    case "StupidFuckingLDAPTimestamp":
                        body = body.Replace(target, DateTime.Now.ToFileTime().ToString());
                        break;
                    default:
                        Console.WriteLine($"ERROR: unsupported replacement type {type}");
                        return 1;
                }
            }
            body = body.Replace("REPLACETIME", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture));
            body = body.Replace("REPLACESEQ", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            body = body.Replace("REPLACEXUID", xuid);
            body = Newtonsoft.Json.Linq.JToken.Parse(body).ToString(Newtonsoft.Json.Formatting.None);

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://v20.events.data.microsoft.com/OneCollector/1.0/")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-json-stream")
            };
            req.Headers.TryAddWithoutValidation("user-agent", "MSDW");
            req.Headers.TryAddWithoutValidation("cache-control", "no-cache");
            req.Headers.TryAddWithoutValidation("accept", "application/x-json-stream");
            req.Headers.TryAddWithoutValidation("reliability-mode", "standard");
            req.Headers.TryAddWithoutValidation("client-version", "EUTC-Windows-C++-no-10.0.22621.3296.amd64fre.ni_release.220506-1250-no");
            req.Headers.TryAddWithoutValidation("apikey", "0890af88a9ed4cc886a14f5e174a2827-9de66c5e-f867-43a8-a7b8-e0ddd481cca4-7548,95c1f21d6cb047a09e7b423c1cb2222e-9965f07b-54fa-498e-9727-9e8d24dec39e-7027");
            req.Headers.TryAddWithoutValidation("Client-Id", "NO_AUTH");
            req.Headers.TryAddWithoutValidation("tickets", $"\"1\"=\"{eventsToken.AuthorizationHeader}\"");

            var resp = await Http.SendAsync(req, ct);
            string respBody = await resp.Content.ReadAsStringAsync(ct);
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} fired ach {achId}: HTTP {(int)resp.StatusCode} {Trunc(respBody, 200)}");
            return resp.IsSuccessStatusCode ? 0 : 1;
        }

        // firelive --ach ID [--xuid N]: capture live traffic with the app's ETW machinery
        // (needs admin: netsh/logman), resolve every candidate's account through the profile
        // API, and only use the token that belongs to the requested account. Never fires with
        // a token whose owner does not match --xuid.
        private static async Task<int> CmdFireLive(string? tokenArg, string? xuidArg, string title, string? achId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(achId))
            {
                Console.WriteLine("firelive needs --ach <apiId>");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(xuidArg))
            {
                Console.WriteLine("firelive needs --xuid (account pin - refuse to guess)");
                return 1;
            }
            string targetXuid = xuidArg.Trim();

            Console.WriteLine($"capturing 30s of live traffic (admin required)... play the game now");
            var candidates = await XAU.Util.Etw.EtwTokenCapture.CaptureCandidates(30);
            Console.WriteLine($"{candidates.Count} candidate(s) captured");
            if (candidates.Count == 0) return 1;

            var client = new PresenceSpoofClient();
            string? matched = null;
            int i = 0;
            foreach (var raw in candidates)
            {
                i++;
                string tok = PresenceSpoofClient.SanitizeXauth(raw);
                if (string.IsNullOrEmpty(tok)) continue;
                string? owner = await client.ResolveXuidAsync(tok, ct);
                bool ok = owner == targetXuid;
                Console.WriteLine($"candidate {i}: len={tok.Length} owner={(owner == null ? "unresolved" : "xid=" + owner[..Math.Min(4, owner.Length)] + "...(masked)")}{(ok ? " <= MATCH" : "")}");
                if (ok) { matched = tok; break; }
            }
            if (matched == null)
            {
                Console.WriteLine("no captured token belongs to the pinned account; firing nothing");
                return 1;
            }
            return await FireWithToken(matched, targetXuid, title, achId, ct);
        }

        // Shared tail of fire/firelive: build the payload for one achievement and POST it.
        private static async Task<int> FireWithToken(string eventsToken, string xuid, string title, string achId, CancellationToken ct)
        {
            Console.WriteLine($"events token source: captured/passed (len={eventsToken.Length})");
            string eventsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "Events");
            string template = File.ReadAllText(Path.Combine(eventsDir, $"{title}.json"));
            var data = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(eventsDir, "Data.json")));
            var criteria = data[title]?["Achievements"]?[achId];
            if (criteria == null)
            {
                Console.WriteLine($"ERROR: no criteria for achievement {achId} in Data.json");
                return 1;
            }

            string body = template;
            foreach (var entry in (Newtonsoft.Json.Linq.JObject)criteria)
            {
                var r = entry.Value!;
                string type = r.Value<string>("ReplacementType") ?? "";
                string target = r.Value<string>("Target") ?? "";
                switch (type)
                {
                    case "Replace":
                        body = body.Replace(target, r.Value<string>("Replacement") ?? "");
                        break;
                    case "RangeInt":
                        body = body.Replace(target, new Random().Next(r.Value<int>("Min"), r.Value<int>("Max")).ToString());
                        break;
                    case "RangeFloat":
                        body = body.Replace(target, ((float)(new Random().NextDouble() * (r.Value<float>("Max") - r.Value<float>("Min")) + r.Value<float>("Min"))).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    case "StupidFuckingLDAPTimestamp":
                        body = body.Replace(target, DateTime.Now.ToFileTime().ToString());
                        break;
                    default:
                        Console.WriteLine($"ERROR: unsupported replacement type {type}");
                        return 1;
                }
            }
            body = body.Replace("REPLACETIME", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture));
            body = body.Replace("REPLACESEQ", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            body = body.Replace("REPLACEXUID", xuid);
            body = Newtonsoft.Json.Linq.JToken.Parse(body).ToString(Newtonsoft.Json.Formatting.None);

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://v20.events.data.microsoft.com/OneCollector/1.0/")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-json-stream")
            };
            req.Headers.TryAddWithoutValidation("user-agent", "MSDW");
            req.Headers.TryAddWithoutValidation("cache-control", "no-cache");
            req.Headers.TryAddWithoutValidation("accept", "application/x-json-stream");
            req.Headers.TryAddWithoutValidation("reliability-mode", "standard");
            req.Headers.TryAddWithoutValidation("client-version", "EUTC-Windows-C++-no-10.0.22621.3296.amd64fre.ni_release.220506-1250-no");
            req.Headers.TryAddWithoutValidation("apikey", "0890af88a9ed4cc886a14f5e174a2827-9de66c5e-f867-43a8-a7b8-e0ddd481cca4-7548,95c1f21d6cb047a09e7b423c1cb2222e-9965f07b-54fa-498e-9727-9e8d24dec39e-7027");
            req.Headers.TryAddWithoutValidation("Client-Id", "NO_AUTH");
            req.Headers.TryAddWithoutValidation("tickets", $"\"1\"=\"{eventsToken}\"");

            var resp = await Http.SendAsync(req, ct);
            string respBody = await resp.Content.ReadAsStringAsync(ct);
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} fired ach {achId} for pinned account: HTTP {(int)resp.StatusCode} {Trunc(respBody, 200)}");
            return resp.IsSuccessStatusCode ? 0 : 1;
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
                // Token optional when an XUID is given: use that account's store-app token
                // from the Gaming Services cache (the class presence-heartbeat requires).
                var cachedForXuid = GamingServicesTokenSource.GetSpoofToken(xuid!);
                if (cachedForXuid == null)
                {
                    Console.WriteLine("ERROR: no --token / XAU_XAUTH given and the Gaming Services cache holds no usable token for this xuid.");
                    return (client, null, null);
                }
                Console.WriteLine($"using Gaming Services cache token for xid={cachedForXuid.Xuid} (expires {cachedForXuid.ExpiresAt:HH:mm:ss})");
                token = cachedForXuid.AuthorizationHeader;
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
            Console.WriteLine("usage: XauSpoofCli probe [--title ID] | ach [--title ID] | watch [--title ID] | run --title ID [--interval S] | stop");
        }

        private static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "...";
    }
}
