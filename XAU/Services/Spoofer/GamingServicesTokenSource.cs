using XAU.Util.Logging;
using System.IO;
using System.Runtime.InteropServices;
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

        /// <summary>
        /// Decrypts every cache record and returns the future-dated http://xboxlive.com Xtokens.
        /// Unreadable/non-JSON/other-RP records are skipped silently -- the cache also holds
        /// title tokens, marketplace tokens and rotated-in-flight records.
        /// </summary>
        public static List<CachedToken> ReadTokens(Action<string>? progress = null)
        {
            var result = new List<CachedToken>();
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AuthCacheRelativePath);
            if (!Directory.Exists(root))
            {
                progress?.Invoke("Gaming Services auth cache not found");
                return result;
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
                    return result;
                }
                catch
                {
                    continue;
                }
                if (clear == null)
                    continue;

                CachedToken? token;
                try
                {
                    token = ParseRecord(clear);
                }
                catch (JsonException)
                {
                    // The cache also holds records that are not JSON user tokens.
                    continue;
                }
                if (token != null)
                    result.Add(token);
            }

            return result
                .DistinctBy(t => t.AuthorizationHeader)
                .Where(t => t.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                .OrderByDescending(t => t.ExpiresAt)
                .ToList();
        }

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

        internal static CachedToken? ParseRecord(byte[] decrypted)
        {
            using var doc = JsonDocument.Parse(decrypted);
            var root = doc.RootElement;

            static string Text(JsonElement e, string name) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            if (Text(root, "IdentityType") != "Xtoken" || Text(root, "RelyingParty") != PresenceRelyingParty)
                return null;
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

            return new CachedToken($"XBL3.0 x={uhs};{token}", xid, expiresAt);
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
