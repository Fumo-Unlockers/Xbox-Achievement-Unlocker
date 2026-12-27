using System.Text;
using Newtonsoft.Json.Linq;

namespace XAU.Services
{
    /// <summary>
    /// Party-verification for captured XBL3.0 tokens. Since 1d9de75 (Nov 25, "drop x5t filter")
    /// the ETW grab picks a score-ranked candidate and can win any XBL3.0 string near
    /// OneCollector traffic -- the Xbox app's XAUTH, other games' title tokens, marketplace
    /// tokens, even other accounts' tickets. The November build worked because the old x5t
    /// filter guaranteed the events relying party.
    /// A captured candidate is accepted when it matches EITHER party:
    /// - the freshly minted OAuth reference grant (EventTokenExchange), or
    /// - the events-RP certificate the November-era capture filter validated
    ///   (IsEventsRpToken, EventsRpX5t "9wLGzMJDNz"); game-issued tickets and
    ///   OAuth-exchange grants are minted by different services, so their JWE
    ///   headers legitimately carry different certs for the same destination.
    /// Mismatch against both -> reject the candidate; no reference mintable ->
    /// the capture stays in the blocked CapturedGameSession class.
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
        /// x5t prefix of the events.xboxlive.com certificate the November-era capture filter
        /// validated (git 1d9de75~1, EventsRpX5t). Game-issued tickets carry this cert; the
        /// OAuth-exchange reference grant carries a different cert for the same destination,
        /// so an accepted candidate matches one of the two.
        /// </summary>
        internal const string NovemberEventsRpX5tPrefix = "9wLGzMJDNz";

        /// <summary>
        /// True when the candidate's JWE header matches the reference events-party grant
        /// (same x5t and identical first-segment bytes) OR carries the November-validated
        /// events-RP certificate (x5t prefix match, same check IsEventsRpToken performed).
        /// </summary>
        internal static bool CandidateMatchesReference(string? candidateJwe, string? referenceJwe)
        {
            var candidate = ParseJwe(candidateJwe);
            if (candidate == null)
                return false;

            // The November filter's check, verbatim semantics: the decoded JWE header must
            // contain the events-RP thumbprint prefix.
            if (candidate.Value.X5t.StartsWith(NovemberEventsRpX5tPrefix, StringComparison.OrdinalIgnoreCase))
                return true;

            var reference = ParseJwe(referenceJwe);
            if (reference == null)
                return false;
            return string.Equals(candidate.Value.X5t, reference.Value.X5t, StringComparison.OrdinalIgnoreCase)
                && candidate.Value.FirstSegment.SequenceEqual(reference.Value.FirstSegment);
        }
    }
}
