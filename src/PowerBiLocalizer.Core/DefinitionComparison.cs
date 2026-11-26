using System.Text.Json.Nodes;
using Microsoft.AnalysisServices.Tabular;

namespace PowerBiLocalizer.Core;

public static class DefinitionComparison
{
    public static bool Equivalent(ItemDefinition expected, ItemDefinition actual, LocalizationRequest request)
    {
        if (expected.Format != actual.Format) return false;
        if (expected.Format == "TMDL")
        {
            using var left = new ModelDocument(expected, request);
            using var right = new ModelDocument(actual, request);
            if (!Compare(JsonNode.Parse(JsonSerializer.SerializeDatabase(left.Database)),
                    JsonNode.Parse(JsonSerializer.SerializeDatabase(right.Database)))) return false;
        }
        var leftParts = expected.Parts.Where(p => p.Path != ".platform" &&
            !(expected.Format == "TMDL" && p.Path.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase))).ToDictionary(p => p.Path);
        var rightParts = actual.Parts.Where(p => p.Path != ".platform" &&
            !(actual.Format == "TMDL" && p.Path.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase))).ToDictionary(p => p.Path);
        if (!leftParts.Keys.ToHashSet().SetEquals(rightParts.Keys)) return false;
        foreach (var (path, left) in leftParts)
        {
            var right = rightParts[path];
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path is "definition.pbir" or "definition.pbism")
            {
                if (!JsonNode.DeepEquals(JsonNode.Parse(left.Text()), JsonNode.Parse(right.Text()))) return false;
            }
            else if (!left.Bytes().SequenceEqual(right.Bytes())) return false;
        }
        return true;
    }

    private static bool Compare(JsonNode? expected, JsonNode? actual)
    {
        if (expected is JsonObject left && actual is JsonObject right)
        {
            foreach (var key in left.Select(p => p.Key).Union(right.Select(p => p.Key)))
            {
                if (key is "modifiedTime" or "refreshedTime" or "structureModifiedTime" or "state") continue;
                if (key == "lineageTag" && !left.ContainsKey(key) && Guid.TryParse(right[key]?.ToString(), out _)) continue;
                if (!Compare(left[key], right[key])) return false;
            }
            return true;
        }
        if (expected is JsonArray a && actual is JsonArray b)
        {
            if (a.Count != b.Count) return false;
            if (a.All(n => n is JsonObject o && o["name"] is JsonValue) &&
                b.All(n => n is JsonObject o && o["name"] is JsonValue))
            {
                var aa = a.OrderBy(n => n!["name"]!.ToString(), StringComparer.Ordinal).ToList();
                var bb = b.OrderBy(n => n!["name"]!.ToString(), StringComparer.Ordinal).ToList();
                return aa.Zip(bb).All(p => Compare(p.First, p.Second));
            }
            return a.Zip(b).All(p => Compare(p.First, p.Second));
        }
        return JsonNode.DeepEquals(expected, actual);
    }
}
