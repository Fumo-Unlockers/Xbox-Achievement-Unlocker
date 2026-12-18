using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace XAU.Services
{
    /// <summary>
    /// Live title search: Microsoft Store autosuggest by name, then the display catalog by
    /// BigCatalogId to resolve the Xbox TitleId from the console package metadata. Neither
    /// call needs authentication. This replaces the stale bundled xbox_games.db as the
    /// primary search source (the DB stays as a fallback and covers titles that were never
    /// in the store catalog, e.g. Xbox 360-era entries).
    /// </summary>
    public static class TitleSearchService
    {
        private const string AutosuggestUrl =
            "https://www.microsoft.com/msstoreapiprod/api/autosuggest?market=en-US&clientId=7F27B536-CF6B-4C65-8638-A0F8CBDFCA65&sources=Microsoft-Terms,Iris-Products,xSearch-Products&filter=+ClientType:StoreWeb&counts=5,1,5&query={0}";
        private const string DisplayCatalogUrl =
            "https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={0}&market=US&languages=en-US,neutral&fieldsTemplate=details&MS-CV=DGU1mcuYo0WMMp%2BF.1";
        private const string XauLolSearchUrl =
            "https://xau.lol/api/v2/search/games";

        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

        public sealed record TitleResult(string Title, string TitleId, bool IsTitleBased);

        /// <summary>
        /// Searches live for a game title. Returns up to maxResults results with a resolvable
        /// Xbox TitleId, or an empty list when the service is unreachable (never throws).
        /// </summary>
        public static async Task<List<TitleResult>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
        {
            var results = new List<TitleResult>();
            if (string.IsNullOrWhiteSpace(query))
                return results;

            string bigIds = await GetSuggestBigIdsAsync(query, cancellationToken);
            if (bigIds.Length == 0)
                return results;

            var doc = await GetStringAsync(string.Format(DisplayCatalogUrl, bigIds), cancellationToken);
            if (doc == null)
                return results;

            using (doc)
            {
                foreach (var product in doc.RootElement.GetProperty("Products").EnumerateArray())
                {
                    string title = product.GetProperty("LocalizedProperties")[0].TryGetProperty("ProductTitle", out var t)
                        ? t.GetString() ?? "" : "";
                    string? titleId = null;
                    if (TryGetConsoleXboxTitleId(product, out var id, out bool titleBased))
                        titleId = id;
                    if (title.Length == 0 || titleId == null)
                        continue;
                    if (results.Any(r => r.TitleId == titleId))
                        continue;
                    results.Add(new TitleResult(title, titleId, titleBased));
                    if (results.Count >= maxResults)
                        break;
                }
            }
            return results;
        }

        /// <summary>
        /// Searches the xau.lol community title database (Fumo's own service backing
        /// xau.lol's game browser). Returns entries with xboxTitleId, isTitleBased and
        /// devices -- the freshest community-maintained source, covering Xbox 360 era too.
        /// The headers mirror the site's own web client; empty list on any failure.
        /// </summary>
        public static async Task<List<TitleResult>> SearchCommunityAsync(string query, CancellationToken cancellationToken = default)
        {
            var results = new List<TitleResult>();
            if (string.IsNullOrWhiteSpace(query))
                return results;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, XauLolSearchUrl);
                request.Headers.TryAddWithoutValidation("x-xau", "xauweb");
                request.Headers.TryAddWithoutValidation("x-xau-language", "en");
                request.Headers.TryAddWithoutValidation("Origin", "https://xau.lol");
                request.Headers.TryAddWithoutValidation("Referer", "https://xau.lol/");
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
                request.Content = new StringContent(
                    JsonSerializer.Serialize(new { titleName = query.Trim() }),
                    Encoding.UTF8, "application/json");

                using var response = await Client.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    return results;

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (!doc.RootElement.TryGetProperty("results", out var items))
                    return results;

                foreach (var item in items.EnumerateArray())
                {
                    string title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    string titleId = item.TryGetProperty("xboxTitleId", out var xid) ? xid.GetString() ?? "" : "";
                    if (title.Length == 0 || titleId.Length == 0)
                        continue;
                    bool titleBased = item.TryGetProperty("isTitleBased", out var itb) &&
                                      (itb.ValueKind == JsonValueKind.Number ? itb.GetInt32() != 0 :
                                       itb.ValueKind == JsonValueKind.True);
                    results.Add(new TitleResult(title, titleId, titleBased));
                }
            }
            catch
            {
                // Service unreachable/shaped differently -- fall through to the other sources.
            }
            return results;
        }

        /// <summary>BigIds of the suggest hits, joined for one displaycatalog call.</summary>
        private static async Task<string> GetSuggestBigIdsAsync(string query, CancellationToken ct)
        {
            var doc = await GetStringAsync(string.Format(AutosuggestUrl, Uri.EscapeDataString(query)), ct);
            if (doc == null || !doc.RootElement.TryGetProperty("ResultSets", out var sets))
                return "";
            var ids = new List<string>();
            using (doc)
            {
                foreach (var set in sets.EnumerateArray())
                {
                    if (!set.TryGetProperty("Suggests", out var suggests)) continue;
                    foreach (var suggest in suggests.EnumerateArray())
                    {
                        if (!suggest.TryGetProperty("Metas", out var metas)) continue;
                        foreach (var meta in metas.EnumerateArray())
                        {
                            if (meta.TryGetProperty("Key", out var k) &&
                                k.GetString() == "BigCatalogId" &&
                                meta.TryGetProperty("Value", out var v) &&
                                v.GetString() is { Length: > 0 } id &&
                                !ids.Contains(id))
                            {
                                ids.Add(id);
                            }
                        }
                    }
                }
            }
            return string.Join(',', ids.Take(8));
        }

        /// <summary>
        /// Resolves the product's Xbox TitleId and console generation. The TitleId lives in the
        /// product's top-level <c>AlternateIds</c> array as {"IdType": "XboxTitleId", "Value":
        /// ...}; the product is title-based when it has a console (Windows.Xbox) package --
        /// Xbox 360-era store entries have no console package.
        /// </summary>
        internal static bool TryGetConsoleXboxTitleId(JsonElement product, out string titleId, out bool titleBased)
        {
            titleId = ""; titleBased = false;

            if (product.TryGetProperty("AlternateIds", out var alternateIds) &&
                alternateIds.ValueKind == JsonValueKind.Array)
            {
                foreach (var alt in alternateIds.EnumerateArray())
                {
                    if (alt.TryGetProperty("IdType", out var type) &&
                        type.GetString() == "XboxTitleId" &&
                        alt.TryGetProperty("Value", out var value) &&
                        value.GetString() is { Length: > 0 } id)
                    {
                        titleId = id;
                        break;
                    }
                }
            }
            if (titleId.Length == 0)
                return false;

            if (product.TryGetProperty("DisplaySkuAvailabilities", out var skus) &&
                skus.ValueKind == JsonValueKind.Array)
            {
                foreach (var sku in skus.EnumerateArray())
                {
                    if (!sku.TryGetProperty("Sku", out var skuEl) ||
                        !skuEl.TryGetProperty("Properties", out var skuProps) ||
                        !skuProps.TryGetProperty("Packages", out var packages) ||
                        packages.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var package in packages.EnumerateArray())
                    {
                        if (package.TryGetProperty("PlatformDependencies", out var platforms) &&
                            platforms.ValueKind == JsonValueKind.Array &&
                            platforms.GetArrayLength() > 0 &&
                            platforms[0].TryGetProperty("PlatformName", out var pn) &&
                            pn.GetString() == "Windows.Xbox")
                        {
                            titleBased = true;
                            return true;
                        }
                    }
                }
            }
            // Store-catalog game without a console package: PC-only listing. Still resolvable
            // (the TitleId is shared across the title's SKUs) but not title-based.
            return true;
        }

        private static async Task<JsonDocument?> GetStringAsync(string url, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                using var response = await Client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                    return null;
                var stream = await response.Content.ReadAsStreamAsync(ct);
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            }
            catch
            {
                return null;
            }
        }
    }
}
