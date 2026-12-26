using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Xunit;

namespace XAU.Tests;

/// <summary>
/// Guards the shipped Events/Data.json against the issue-554 regression: the
/// integer leaf values of an ext.metadata.f field tree are Common Schema 4.0
/// data type codes (4 = Int32), not achievement ids. Recipes whose metadata
/// tree declares several fields (the crawler-captured envelope shape) must
/// carry type codes; a single-field tree may instead carry a semantic value
/// (e.g. a 1-based ordinal), which is a different, intentionally allowed shape.
/// </summary>
public class EventsMetadataTypeCodeTests
{
    private static readonly Lazy<string> RepoEventsDataPathLazy = new(() =>
    {
        string dir = AppContext.BaseDirectory!;
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, "Events", "Data.json");
            if (File.Exists(candidate))
                return candidate;
            dir = Path.GetDirectoryName(dir)!;
        }
        throw new FileNotFoundException("Events/Data.json not found above " + AppContext.BaseDirectory);
    });

    private static string RepoEventsDataPath() => RepoEventsDataPathLazy.Value;

    // The dataset is ~13 MB; parse it once, not once per theory case.
    private static readonly Lazy<JsonDocument> DataDoc =
        new(() => JsonDocument.Parse(File.ReadAllText(RepoEventsDataPathLazy.Value)));

    /// <summary>
    /// Collects the field key names declared inside any properties/measurements
    /// f-tree under the metadata root. A tree keyed by a single name (e.g. one
    /// AchievementId ordinal) is the intentionally allowed single-field shape.
    /// </summary>
    private static void CollectFieldKeyNames(JsonElement element, HashSet<string> keyNames)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;
        foreach (var sectionName in new[] { "properties", "measurements" })
        {
            if (element.TryGetProperty(sectionName, out var section) &&
                section.ValueKind == JsonValueKind.Object &&
                section.TryGetProperty("f", out var fields) &&
                fields.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in fields.EnumerateObject())
                    keyNames.Add(field.Name);
            }
        }
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object ||
                property.Value.ValueKind == JsonValueKind.Array)
                CollectFieldKeyNames(property.Value, keyNames);
        }
    }

    private static void CollectIntLeaves(JsonElement element, List<int> leaves)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    CollectIntLeaves(property.Value, leaves);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectIntLeaves(item, leaves);
                break;
            case JsonValueKind.Number:
                if (element.TryGetInt32(out int value))
                    leaves.Add(value);
                break;
        }
    }

    public static IEnumerable<object[]> MultiFieldTitles()
    {
        var root = DataDoc.Value.RootElement;
        foreach (var title in root.EnumerateObject())
        {
            if (title.Value.ValueKind != JsonValueKind.Object ||
                !title.Value.TryGetProperty("Achievements", out var achievements))
                continue;
            foreach (var recipe in achievements.EnumerateObject())
            {
                if (!recipe.Value.TryGetProperty("MetaDataReplacement", out var md) ||
                    md.ValueKind != JsonValueKind.Object ||
                    !md.TryGetProperty("Replacement", out var replacement) ||
                    replacement.ValueKind != JsonValueKind.String)
                    continue;
                var text = replacement.GetString();
                if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith("{"))
                    continue; // splice fragments and legacy stat names are by design
                // A trailing comma after the value is a legitimate splice form
                // (the template's token slot may have no comma of its own); the
                // render test is the authority for that. Strip it here so the
                // type-code check can still inspect the tree.
                var trimmed = text.TrimEnd().TrimEnd(',').TrimEnd();
                // Some load-bearing crawler strings leave braces open on
                // purpose (the template closes them); those cannot be inspected
                // standalone and are covered by the render test.
                JsonDocument parsed;
                try
                {
                    parsed = JsonDocument.Parse(trimmed);
                }
                catch (JsonException)
                {
                    continue;
                }
                using (parsed)
                {
                    if (!parsed.RootElement.TryGetProperty("f", out var f))
                        continue;
                    var keyNames = new HashSet<string>();
                    CollectFieldKeyNames(f, keyNames);
                    if (keyNames.Count > 1)
                        yield return new object[] { title.Name, recipe.Name };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(MultiFieldTitles))]
    public void MultiFieldMetadataTrees_CarryCommonSchemaTypeCodes(string titleId, string recipeKey)
    {
        var replacement = DataDoc.Value.RootElement
            .GetProperty(titleId).GetProperty("Achievements").GetProperty(recipeKey)
            .GetProperty("MetaDataReplacement")
            .GetProperty("Replacement").GetString()!;
        // Trim the splice comma and tolerate load-bearing open braces the way
        // the enumerator does; the render test is the authority for those.
        var text = replacement.TrimEnd().TrimEnd(',').TrimEnd();
        using var parsed = JsonDocument.Parse(text);
        var f = parsed.RootElement.GetProperty("f");

        var leaves = new List<int>();
        CollectIntLeaves(f, leaves);

        Assert.NotEmpty(leaves);
        // Common Schema 4.0 scalar type codes fit in a byte; achievement keys
        // (double digits and up) are not type codes and get dropped by the backend.
        Assert.All(leaves, value => Assert.InRange(value, 0, 31));
    }
}
