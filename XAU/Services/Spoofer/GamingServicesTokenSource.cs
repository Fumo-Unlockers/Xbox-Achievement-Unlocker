using XAU.Util.Logging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace XAU.Services.Spoofer
{
    /// <summary>
    /// Reads the signed-in user's Xbox XSTS tokens from the Gaming Services auth cache on disk
    /// (%LOCALAPPDATA%\Packages\Microsoft.GamingServices_8wekyb3d8bbwe\LocalState\Auth). The
    /// records are DPAPI/NCrypt-protected for the CURRENT Windows user, so reading them needs
    /// no elevation, no process-memory access and no network capture. The http://xboxlive.com
    /// Xtoken carries the store-app claim set the presence heartbeat requires -- the token
    /// class no login flow can mint (see Doc/Presence-OAuth-403.md).
    ///
    /// Only statuses and masked identifiers are ever logged; token and claim VALUES never are.
    /// </summary>
    public static class GamingServicesTokenSource
    {
        private const string AuthCacheRelativePath = @"Packages\Microsoft.GamingServices_8wekyb3d8bbwe\LocalState\Auth";
        private const string PresenceRelyingParty = "http://xboxlive.com";

        [DllImport("ncrypt.dll")]
        private static extern int NCryptUnprotectSecret(out IntPtr descriptor, uint flags, byte[] blob, uint blobLength, IntPtr memory, IntPtr window, out IntPtr data, out uint dataSize);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptCloseProtectionDescriptor(IntPtr descriptor);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        public sealed record CachedToken(string AuthorizationHeader, string Xuid, DateTimeOffset ExpiresAt);

        internal sealed record DecryptedRecord(string IdentityType, string RelyingParty, string Token, DateTimeOffset ExpiresAt, string Uhs, string Xid);

        /// <summary>
        /// Decrypts every cache record. Unreadable/non-JSON records are skipped silently --
        /// the cache also holds title tokens, marketplace tokens and rotated-in-flight records.
        /// </summary>
        private static IEnumerable<DecryptedRecord> DecryptRecords(Action<string>? progress)
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AuthCacheRelativePath);
            if (!Directory.Exists(root))
            {
                progress?.Invoke("Gaming Services auth cache not found");
                yield break;
            }

            foreach (string path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 8
            }))
            {
                if (new FileInfo(path).Length > 4 * 1024 * 1024)
                    continue;

                byte[]? clear;
                try
                {
                    clear = Unprotect(File.ReadAllBytes(path));
                }
                catch (UnauthorizedAccessException)
                {
                    progress?.Invoke("Windows denied access to the Gaming Services cache");
                    yield break;
                }
                catch
                {
                    continue;
                }
                if (clear == null)
                    continue;

                DecryptedRecord? record;
                try
                {
                    record = ParseDecryptedRecord(clear);
                }
                catch (JsonException)
                {
                    // The cache also holds records that are not JSON user tokens.
                    continue;
                }
                if (record != null)
                    yield return record;
            }
        }

        /// <summary>
        /// Decrypts every cache record and returns the future-dated http://xboxlive.com Xtokens.
        /// </summary>
        public static List<CachedToken> ReadTokens(Action<string>? progress = null) =>
            DecryptRecords(progress)
                .Where(r => r.IdentityType == "Xtoken" && r.RelyingParty == PresenceRelyingParty)
                .Select(r => new CachedToken($"XBL3.0 x={r.Uhs};{r.Token}", r.Xid, r.ExpiresAt))
                .DistinctBy(t => t.AuthorizationHeader)
                .Where(t => t.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                .OrderByDescending(t => t.ExpiresAt)
                .ToList();

        /// <summary>
        /// Returns the freshest cached spoof authorization belonging to the signed-in account
        /// (matched on the record's own DisplayClaims xid), or null when the cache holds none.
        /// </summary>
        public static CachedToken? GetSpoofToken(string xuid, Action<string>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(xuid))
                return null;
            var candidates = ReadTokens(progress);
            var match = candidates.FirstOrDefault(t => string.Equals(t.Xuid, xuid, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                progress?.Invoke(candidates.Count == 0
                    ? "no future-dated xboxlive.com tokens in Gaming Services cache"
                    : $"cache holds {candidates.Count} token(s) but none for this account");
                DiagLog.Write($"[SPOOF] Gaming Services cache: {candidates.Count} usable token(s), no match for this account");
                return null;
            }
            progress?.Invoke($"using Gaming Services cache token (expires {match.ExpiresAt:HH:mm:ss})");
            DiagLog.Write($"[SPOOF] Gaming Services cache token selected (expires {match.ExpiresAt:u})");
            return match;
        }

        /// <summary>
        /// Returns the freshest future-dated xboxlive.com Xtoken from the cache together with its
        /// own xid — for callers (the headless CLI) that do not know the account in advance.
        /// </summary>
        public static CachedToken? GetSpoofTokenAnyAccount(Action<string>? progress = null)
        {
            var match = ReadTokens(progress).OrderByDescending(t => t.ExpiresAt).FirstOrDefault();
            if (match == null)
            {
                progress?.Invoke("no future-dated xboxlive.com tokens in Gaming Services cache");
                return null;
            }
            progress?.Invoke($"using Gaming Services cache token (expires {match.ExpiresAt:HH:mm:ss})");
            return match;
        }

        private static string RecordText(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        internal static DecryptedRecord? ParseDecryptedRecord(byte[] decrypted)
        {
            using var doc = JsonDocument.Parse(decrypted);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string Text(JsonElement e, string name) => RecordText(e, name);

            if (!root.TryGetProperty("TokenData", out var tokenData) || tokenData.ValueKind != JsonValueKind.Object)
                return null;

            string token = Text(tokenData, "Token");
            string notAfterText = Text(tokenData, "NotAfter");
            if (token.Length == 0 || !DateTimeOffset.TryParse(notAfterText, out var expiresAt))
                return null;

            // The header needs the user hash; the record carries it in DisplayClaims/xui.
            if (!tokenData.TryGetProperty("DisplayClaims", out var displayClaims))
                return null;
            JsonElement xui = displayClaims.ValueKind == JsonValueKind.Object && displayClaims.TryGetProperty("xui", out var x)
                ? x : default;
            string uhs = "", xid = "";
            if (xui.ValueKind == JsonValueKind.Array && xui.GetArrayLength() > 0)
            {
                uhs = Text(xui[0], "uhs");
                xid = Text(xui[0], "xid");
            }
            else if (xui.ValueKind == JsonValueKind.Object)
            {
                uhs = Text(xui, "uhs");
                xid = Text(xui, "xid");
            }
            if (uhs.Length == 0 || xid.Length == 0)
                return null;

            return new DecryptedRecord(Text(root, "IdentityType"), Text(root, "RelyingParty"), token, expiresAt, uhs, xid);
        }

        private const string AuthUserRelyingParty = "http://auth.xboxlive.com";
        private const string EventsRelyingParty = "http://events.xboxlive.com";

        private static readonly HttpClient XstsClient = new() { Timeout = TimeSpan.FromSeconds(20) };

        /// <summary>
        /// Mints an events-party authorization from the cache's user token (Utoken,
        /// http://auth.xboxlive.com): verifies the account via an xboxlive.com identity
        /// exchange, then exchanges the same user token to http://events.xboxlive.com.
        /// Returns the "XBL3.0 x={uhs};{token}" header value and the grant expiry, or null
        /// when the cache holds no usable user token for this account (400/401 exchanges
        /// mean the cached user token is stale -- Gaming Services rotates it in that case).
        /// </summary>
        public static async Task<CachedToken?> GetEventsTokenAsync(string xuid, Action<string>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(xuid))
                return null;

            // User tokens carry NO xid claim (DisplayClaims/xid is empty on Utokens), so the
            // account match is verified through the xboxlive.com identity exchange below --
            // not by filtering on the record's display claims.
            var userTokens = DecryptRecords(progress)
                .Where(r => r.IdentityType == "Utoken" && r.RelyingParty == AuthUserRelyingParty)
                .Where(r => r.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                .OrderByDescending(r => r.ExpiresAt)
                .ToList();
            if (userTokens.Count == 0)
            {
                progress?.Invoke("no usable user token in the Gaming Services cache");
                DiagLog.Write("[EVENTS] Gaming Services cache: no future-dated Utoken for this account");
                return null;
            }

            foreach (var record in userTokens)
            {
                using var identity = await ExchangeAsync(record.Token, PresenceRelyingParty);
                if (identity == null)
                    continue;

                // The identity exchange must be the SAME account, then the uhs for the header
                // comes from the identity grant's DisplayClaims (authoritative, not the cache).
                string uhs = "", xid = "";
                if (identity.RootElement.TryGetProperty("DisplayClaims", out var dc) &&
                    dc.TryGetProperty("xui", out var xui))
                {
                    JsonElement claim = xui.ValueKind == JsonValueKind.Array && xui.GetArrayLength() > 0 ? xui[0] : xui;
                    uhs = RecordText(claim, "uhs");
                    xid = RecordText(claim, "xid");
                }
                if (uhs.Length == 0 || !string.Equals(xid, xuid, StringComparison.OrdinalIgnoreCase))
                {
                    DiagLog.Write("[EVENTS] Gaming Services cache user token belongs to another account; skipping");
                    continue;
                }

                using var events = await ExchangeAsync(record.Token, EventsRelyingParty);
                if (events == null)
                {
                    DiagLog.Write("[EVENTS] events-party exchange failed for the cached user token");
                    return null;
                }

                string eventToken = RecordText(events.RootElement, "Token");
                string notAfter = RecordText(events.RootElement, "NotAfter");
                if (eventToken.Length == 0 || !DateTimeOffset.TryParse(notAfter, out var expiresAt) ||
                    expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
                {
                    DiagLog.Write("[EVENTS] events-party grant missing or already expired");
                    return null;
                }

                DiagLog.Write($"[EVENTS] events token minted from Gaming Services cache (expires {expiresAt:u})");
                // The telemetry tickets header and IsEventsTokenValid expect the ticket form
                // "x:XBL3.0 x=<uhs>;<token>" (the shape Solitaire's ETW capture used to yield).
                return new CachedToken($"x:XBL3.0 x={uhs};{eventToken}", xuid, expiresAt);
            }
            return null;
        }

        private static async Task<JsonDocument?> ExchangeAsync(string userToken, string relyingParty)
        {
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                Properties = new { SandboxId = "RETAIL", UserTokens = new[] { userToken } },
                RelyingParty = relyingParty,
                TokenType = "JWT"
            });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await XstsClient.PostAsync("https://xsts.auth.xboxlive.com/xsts/authorize", content);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
                return null;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Xbox authentication returned HTTP {(int)response.StatusCode}.");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        private static byte[]? Unprotect(byte[] blob)
        {
            IntPtr descriptor = IntPtr.Zero, data = IntPtr.Zero;
            uint size = 0;
            try
            {
                int result = NCryptUnprotectSecret(out descriptor, 0x40, blob, (uint)blob.Length, IntPtr.Zero, IntPtr.Zero, out data, out size);
                // 5 = ERROR_NO_SUCH_LOGON_SESSION, 0x80090010 = NTE_PERM: Windows refuses
                // access to the cache record; treat like an unreadable file.
                if (result == 5 || unchecked((uint)result) == 0x80090010)
                    throw new UnauthorizedAccessException("Windows denied access to the Gaming Services cache.");
                if (result != 0 || size == 0 || size > 4 * 1024 * 1024)
                    return null;
                var bytes = new byte[size];
                Marshal.Copy(data, bytes, 0, (int)size);
                return bytes;
            }
            finally
            {
                if (data != IntPtr.Zero) LocalFree(data);
                if (descriptor != IntPtr.Zero) NCryptCloseProtectionDescriptor(descriptor);
            }
        }
    }
}
