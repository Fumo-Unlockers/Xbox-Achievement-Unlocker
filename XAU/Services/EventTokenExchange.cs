using System.Net.Http;
using System.Text;
using Newtonsoft.Json.Linq;
using XboxAuthNet.XboxLive;
using XboxAuthNet.XboxLive.Crypto;

namespace XAU.Services
{
    /// <summary>
    /// Mints the events token the way the console and mobile apps do: a proof-of-possession
    /// device token plus the Microsoft sign-in access token, exchanged into an XSTS ticket for
    /// http://events.xboxlive.com. That relying party is what the events pipeline validates; a
    /// ticket for any other party is accepted by the telemetry endpoint but silently dropped.
    /// </summary>
    internal static class EventTokenExchange
    {
        private const string AuthParty = "http://auth.xboxlive.com";
        private const string IdentityParty = "http://xboxlive.com";
        private const string EventsParty = "http://events.xboxlive.com";

        internal sealed record Grant(string AuthorizationHeader, DateTimeOffset? ExpiresAt);

        /// <param name="accessToken">The Microsoft sign-in access token (the OAuth response's AccessToken).</param>
        /// <param name="expectedXuid">The signed-in account; every identity claim is checked against it.</param>
        /// <exception cref="InvalidOperationException">Any Xbox step refused the exchange.</exception>
        public static async Task<Grant> ExchangeAsync(HttpClient http, string accessToken, string expectedXuid)
        {
            var signer = new XboxRequestSigner(new ECDCertificatePopCryptoProvider());

            async Task<JObject> Post(string url, object body, bool signed)
            {
                var json = JObject.FromObject(body).ToString(Newtonsoft.Json.Formatting.None);
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                request.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
                if (signed)
                    request.Headers.TryAddWithoutValidation("Signature", signer.SignRequest(url, "", json));
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"Xbox authentication refused (HTTP {(int)response.StatusCode}).");
                var text = await response.Content.ReadAsStringAsync();
                return JObject.Parse(text);
            }

            static string Token(JObject doc) =>
                doc.Value<string>("Token") ?? throw new InvalidOperationException("Xbox authentication returned no token.");

            static JObject Claims(JObject doc) =>
                doc["DisplayClaims"]?["xui"] as JObject
                ?? (doc["DisplayClaims"]?["xui"] is JArray array && array.Count == 1 ? (JObject)array[0] : null)
                ?? throw new InvalidOperationException("Xbox authentication returned ambiguous identity claims.");

            static string Text(JObject claims, string key) => claims.Value<string>(key) ?? "";

            if (!ulong.TryParse(expectedXuid, out _) || string.IsNullOrWhiteSpace(accessToken))
                throw new InvalidOperationException("Events token exchange needs a signed-in Microsoft session.");

            // Proof-of-possession device token: the signature header proves we hold the proof key.
            var device = await Post("https://device.auth.xboxlive.com/device/authenticate", new
            {
                RelyingParty = AuthParty,
                TokenType = "JWT",
                Properties = new
                {
                    AuthMethod = "ProofOfPossession",
                    Id = "{" + Guid.NewGuid() + "}",
                    DeviceType = XboxDeviceTypes.Win32,
                    Version = "0.0.0",
                    ProofKey = signer.ProofKey,
                    SerialNumber = "{" + Guid.NewGuid() + "}"
                }
            }, signed: true);

            var user = await Post("https://user.auth.xboxlive.com/user/authenticate", new
            {
                RelyingParty = AuthParty,
                TokenType = "JWT",
                Properties = new
                {
                    AuthMethod = "RPS",
                    SiteName = "user.auth.xboxlive.com",
                    RpsTicket = "t=" + accessToken
                }
            }, signed: false);

            var properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { Token(user) },
                DeviceToken = Token(device)
            };

            // Identity ticket first: prove the exchange belongs to the signed-in account before
            // anything touches the events party.
            var identity = await Post("https://xsts.auth.xboxlive.com/xsts/authorize", new
            {
                RelyingParty = IdentityParty,
                TokenType = "JWT",
                Properties = properties
            }, signed: false);
            var claim = Claims(identity);
            string userHash = Text(claim, "uhs");
            string xid = Text(claim, "xid");
            if (userHash.Length == 0 || userHash.Any(char.IsWhiteSpace) || userHash.Contains(';') ||
                (xid.Length > 0 && xid != expectedXuid))
                throw new InvalidOperationException("Xbox identity does not match the signed-in account.");

            using (var request = new HttpRequestMessage(HttpMethod.Get,
                "https://profile.xboxlive.com/users/me/profile/settings?settings=Gamertag"))
            {
                request.Headers.TryAddWithoutValidation("Authorization", $"XBL3.0 x={userHash};{Token(identity)}");
                request.Headers.TryAddWithoutValidation("x-xbl-contract-version", "2");
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("Xbox profile verification refused.");
                var profile = JObject.Parse(await response.Content.ReadAsStringAsync());
                var users = profile["profileUsers"] as JArray;
                if (users == null || users.Count != 1 || users[0].Value<string>("id") != expectedXuid)
                    throw new InvalidOperationException("Xbox profile does not match the signed-in account.");
            }

            var events = await Post("https://xsts.auth.xboxlive.com/xsts/authorize", new
            {
                RelyingParty = EventsParty,
                TokenType = "JWT",
                Properties = properties
            }, signed: false);
            var eventClaim = Claims(events);
            string eventXid = Text(eventClaim, "xid");
            if (Text(eventClaim, "uhs") != userHash || (eventXid.Length > 0 && eventXid != expectedXuid))
                throw new InvalidOperationException("Events ticket identity does not match the signed-in account.");
            // NotAfter sits at the top level of the XSTS response, but shapes vary and some
            // locales break a culture-sensitive TryParse. A missing expiry is not fatal: the
            // caller falls back to its own age rule, so parse tolerantly and hand back null.
            string notAfter = Text(events, "NotAfter");
            DateTimeOffset? expiry = null;
            if (DateTimeOffset.TryParse(notAfter, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) &&
                parsed > DateTimeOffset.UtcNow.AddMinutes(1))
                expiry = parsed;

            return new Grant($"x:XBL3.0 x={userHash};{Token(events)}", expiry);
        }
    }
}
