using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace XAU.Tests;

/// <summary>
/// Renders every shipped recipe of every title through the same replacement
/// chain the unlock button uses (AchievementsViewModel.UnlockAchievement:
/// apply each recipe step in order, then REPLACETIME/REPLACESEQ/REPLACEXUID,
/// then JObject.Parse) and asserts the rendered envelope is valid JSON with
/// no leftover placeholder tokens. This is the guard for the classes that
/// slipped past per-value checks: splice commas that the template context
/// requires, crawler strings whose truncation is load-bearing for the
/// template's brace structure, template trailing commas after criteria
/// tokens, and metadata values that leave a template slot unbalanced.
/// </summary>
public class EventsRenderTests
{
    private static readonly Lazy<(string RepoDir, string DataPath)> RepoEventsLazy =
        new(() =>
        {
            string dir = AppContext.BaseDirectory!;
            for (int i = 0; i < 6 && dir != null; i++)
            {
                string candidate = Path.Combine(dir, "Events");
                if (File.Exists(Path.Combine(candidate, "Data.json")))
                    return (candidate, Path.Combine(candidate, "Data.json"));
                dir = Path.GetDirectoryName(dir)!;
            }
            throw new FileNotFoundException("Events/Data.json not found above " + AppContext.BaseDirectory);
        });

    private static (string RepoDir, string DataPath) RepoEvents() => RepoEventsLazy.Value;

    // The dataset is ~13 MB; parse it once, not once per theory case.
    private static readonly Lazy<JObject> DataJson =
        new(() => JObject.Parse(File.ReadAllText(RepoEvents().DataPath)));

    public static IEnumerable<object[]> AllRecipes()
    {
        var data = DataJson.Value;
        foreach (var title in data.Properties())
        {
            if (title.Name == "SupportedTitleIDs" ||
                !(title.Value is JObject t) || t["Achievements"] is not JObject achievements)
                continue;
            foreach (var recipe in achievements.Properties())
                yield return new object[] { title.Name, recipe.Name };
        }
    }

    [Theory]
    [MemberData(nameof(AllRecipes))]
    public void EveryRecipe_RendersToValidJsonWithoutLeftoverTokens(string titleId, string recipeKey)
    {
        var (repoDir, _) = RepoEvents();
        string templatePath = Path.Combine(repoDir, titleId + ".json");
        Assert.True(File.Exists(templatePath), $"missing template {titleId}.json");

        var data = DataJson.Value;
        var steps = (JObject)data[titleId]!["Achievements"]![recipeKey]!;
        string body = File.ReadAllText(templatePath);

        foreach (var stepProp in steps.Properties())
        {
            if (stepProp.Value is not JObject step)
                continue; // legacy recipes carry bare-value steps; nothing to apply
            var type = (string)step["ReplacementType"]!;
            var target = (string)step["Target"]!;
            switch (type)
            {
                case "Replace":
                    body = body.Replace(target, (string)step["Replacement"]!);
                    break;
                case "RangeInt":
                    body = body.Replace(target, ((int)step["Min"]!).ToString());
                    break;
                case "RangeFloat":
                    body = body.Replace(target, "1.0");
                    break;
                case "StupidFuckingLDAPTimestamp":
                    body = body.Replace(target, "133000000000000000");
                    break;
                default:
                    Assert.Fail($"unknown ReplacementType '{type}' in {titleId}/{recipeKey}");
                    break;
            }
        }
        body = body.Replace("REPLACETIME", "2026-12-26T00:00:00.0000000Z")
                   .Replace("REPLACESEQ", "1")
                   .Replace("REPLACEXUID", "1");

        // JObject.Parse is what the app runs before sending; a failure here is
        // the "Invalid Event Data" dialog users would see on every unlock.
        var rendered = JObject.Parse(body);

        var leftovers = new List<string>();
        foreach (var token in rendered.DescendantsAndSelf())
        {
            if (token is JValue v && v.Type == JTokenType.String)
            {
                var s = (string)v!;
                if (s.Contains("REPLACE") && System.Text.RegularExpressions.Regex.IsMatch(
                        s, "REPLACE[A-Z0-9_]*"))
                    leftovers.Add(s);
            }
        }
        Assert.True(leftovers.Count == 0,
            $"{titleId}/{recipeKey} rendered with leftover placeholder tokens: {string.Join(", ", leftovers.Distinct())}");
    }
}
