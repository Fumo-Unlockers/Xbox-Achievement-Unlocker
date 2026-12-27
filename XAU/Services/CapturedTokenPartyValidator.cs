using System.Text;
using Newtonsoft.Json.Linq;

namespace XAU.Services
{
    /// <summary>
    /// Party-verification for captured XBL3.0 tokens. Since 1d9de75 (Nov 25, "drop x5t filter")
    /// the ETW grab picks a score-ranked candidate and can win any XBL3.0 string near
    /// OneCollector traffic -- the Xbox app's XAUTH, other games' title tokens, marketplace
    /// tokens, even other accounts' tickets. The November build worked because the old x5t
    /// filter guaranteed the events relying party. This restores that guarantee without a
    /// hardcoded thumbprint: the caller mints a reference events-party grant with
    /// EventTokenExchange and the candidate must match its JWE header (x5t plus the raw first
    /// segment bytes), so certificate rotation stays safe. Mismatch -> reject the candidate;
    /// no reference mintable -> the capture stays in the blocked CapturedGameSession class.
    /// </summary>
    internal static class CapturedTokenPartyValidator
    {
        /// <summary>
        /// Pulls the JWE compact token out of an authorization header
        /// ("x:XBL3.0 x=&lt;uhs&gt;;&lt;jwe&gt;" or "XBL3.0 x=&lt;uhs&gt;;&lt;jwe&gt;").
        /// </summary>
        internal static string? ExtractJwe(string? authorizationHeader)
        {
            if (string.IsNullOrWhiteSpace(authorizationHeader))
                return null;
            string trimmed = authorizationHeader.Trim();
            int separator = trimmed.LastIndexOf(';');
            string jwe = separator >= 0 ? trimmed[(separator + 1)..].Trim() : trimmed;
            return jwe.Length > 0 ? jwe : null;
        }

        /// <summary>
        /// Decodes a JWE compact token into its x5t header claim and the raw first-segment
        /// bytes. Returns null for anything that is not a five-segment JWE with an x5t.
        /// </summary>
        internal static (string X5t, byte[] FirstSegment)? ParseJwe(string? jwe)
        {
            if (string.IsNullOrWhiteSpace(jwe))
                return null;
            string[] segments = jwe.Split('.');
            if (segments.Length != 5 || segments.Any(s => s.Length == 0))
                return null;
            try
            {
                byte[] headerBytes = System.Buffers.Text.Base64Url.DecodeFromChars(segments[0]);
                string? x5t = JObject.Parse(Encoding.UTF8.GetString(headerBytes)).Value<string>("x5t");
                if (string.IsNullOrEmpty(x5t))
                    return null;
                byte[] firstSegment = Encoding.UTF8.GetBytes(segments[0]);
                return (x5t, firstSegment);
            }
            catch (FormatException)
            {
                return null;
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// True when the candidate's JWE header matches the reference events-party grant:
        /// same x5t (case-insensitive; base64url is case-sensitive in principle but the
        /// thumbprint comparison is deliberately tolerant) and identical first-segment bytes.
        /// </summary>
        internal static bool CandidateMatchesReference(string? candidateJwe, string? referenceJwe)
        {
            var candidate = ParseJwe(candidateJwe);
            var reference = ParseJwe(referenceJwe);
            if (candidate == null || reference == null)
                return false;
            return string.Equals(candidate.Value.X5t, reference.Value.X5t, StringComparison.OrdinalIgnoreCase)
                && candidate.Value.FirstSegment.SequenceEqual(reference.Value.FirstSegment);
        }
    }
}
