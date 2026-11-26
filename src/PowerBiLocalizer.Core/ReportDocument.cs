using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PowerBiLocalizer.Core;

public sealed class ReportDocument
{
    private static readonly HashSet<string> AutomaticTextCharts = new(StringComparer.Ordinal)
    {
        "barChart", "columnChart", "clusteredBarChart", "clusteredColumnChart",
        "hundredPercentStackedBarChart", "hundredPercentStackedColumnChart",
        "lineChart", "areaChart", "stackedAreaChart", "lineStackedColumnComboChart",
        "lineClusteredColumnComboChart", "pieChart", "donutChart"
    };
    private readonly ItemDefinition original;
    private readonly Dictionary<string, JsonNode> documents = [];
    private readonly List<JsonNode> themes = [];
    public List<Diagnostic> Diagnostics { get; } = [];
    public int Bindings { get; private set; }

    public ReportDocument(ItemDefinition definition)
    {
        definition.Validate();
        if (definition.Format != "PBIR")
            throw new InvalidDataException("PBIR-Legacy and non-PBIR reports are not supported.");
        original = definition;
        foreach (var part in definition.Parts.Where(p => p.Path.StartsWith("definition/", StringComparison.Ordinal) &&
                                                        p.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            documents.Add(part.Path, JsonNode.Parse(part.Text()) ?? throw new InvalidDataException($"Empty JSON: {part.Path}."));
        _ = definition.Required("definition.pbir");
        _ = definition.Required("definition/report.json");
        _ = definition.Required("definition/version.json");
        ReadThemes();
    }

    public Guid ModelId()
    {
        var binding = JsonNode.Parse(original.Required("definition.pbir").Text())?["datasetReference"]?["byConnection"];
        if (binding is null)
            throw new InvalidDataException("Service reports must use a byConnection semantic-model binding.");
        foreach (var property in new[] { "pbiModelDatabaseName", "semanticModelId" })
            if (Guid.TryParse(binding[property]?.ToString(), out var id)) return id;
        var connection = binding["connectionString"]?.GetValue<string>() ?? "";
        var match = Regex.Match(connection, @"(?:^|;)\s*semanticmodelid\s*=\s*([0-9a-f-]{36})(?:;|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (match.Success && Guid.TryParse(match.Groups[1].Value, out var modelId)) return modelId;
        throw new InvalidDataException("Cannot resolve the report's semantic model UUID from its connection.");
    }

    private void ReadThemes()
    {
        var report = documents["definition/report.json"];
        foreach (var type in new[] { "baseTheme", "customTheme" })
        {
            var name = report["themeCollection"]?[type]?["name"]?.GetValue<string>();
            if (name is null) continue;
            var packages = report["resourcePackages"] as JsonArray ?? [];
            var paths = packages.SelectMany(p => (p?["items"] as JsonArray ?? [])
                .Where(i => i?["name"]?.GetValue<string>() == name)
                .Select(i => "StaticResources/" + p!["name"]!.GetValue<string>() + "/" + i!["path"]!.GetValue<string>())).ToList();
            var part = original.Parts.SingleOrDefault(p => paths.Contains(p.Path, StringComparer.Ordinal));
            if (part is null)
            {
                Diagnostics.Add(new("missing-theme", $"Cannot resolve active theme {name}; inherited text cannot be safely inventoried."));
                continue;
            }
            themes.Add(JsonNode.Parse(part.Text()) ?? throw new InvalidDataException($"Empty theme {name}."));
        }
    }

    public void DiscoverExistingText(ModelDocument model)
    {
        foreach (var document in documents.Values)
        {
            if (document["visual"] is not JsonObject visual) continue;
            var wrappers = new List<JsonNode?>();
            foreach (var kind in new[] { "title", "subTitle" })
                wrappers.AddRange((visual["visualContainerObjects"]?[kind] as JsonArray ?? [])
                    .Select(entry => entry?["properties"]?["text"]));
            if (visual["visualType"]?.GetValue<string>() == "textbox")
                wrappers.AddRange((visual["objects"]?["values"] as JsonArray ?? [])
                    .Select(entry => entry?["properties"]?["expr"]));
            foreach (var wrapper in wrappers)
                if (wrapper?["expr"]?["Measure"] is JsonObject measure &&
                    measure["Expression"]?["SourceRef"]?["Entity"] is JsonValue table &&
                    measure["Property"] is JsonValue name)
                    _ = model.ExistingText(table.GetValue<string>(), name.GetValue<string>());
        }
    }

    public void Collect(ModelDocument model)
    {
        foreach (var (path, document) in documents.Where(p => p.Key.EndsWith("/visual.json", StringComparison.Ordinal)))
        {
            if (document["visual"] is not JsonObject visual) continue;
            var type = visual["visualType"]?.GetValue<string>() ?? "";
            var removedLabels = RemoveRedundantFieldLabels(visual["query"], model);
            if (removedLabels > 0)
                Diagnostics.Add(new("redundant-field-labels",
                    $"Removed {removedLabels} redundant field label overrides in {path}; labels now use model translations.", false));
            foreach (var role in (visual["query"]?["queryState"] as JsonObject)?.ToList() ?? [])
                if ((role.Value?["projections"] as JsonArray ?? []).Any(p => p?["displayName"] is not null))
                    Diagnostics.Add(new("field-label-override",
                        $"A projection displayName overrides a model caption in {path}; automatic multilingual field labels are not supported for that override."));
            if (type == "textbox")
            {
                var objects = EnsureObject(visual, "objects");
                var values = objects["values"] as JsonArray;
                var index = 0;
                foreach (var entry in objects["general"] as JsonArray ?? [])
                    foreach (var paragraph in entry?["properties"]?["paragraphs"] as JsonArray ?? [])
                        foreach (var run in paragraph?["textRuns"] as JsonArray ?? [])
                        {
                            if (run?["value"] is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                                !string.IsNullOrWhiteSpace(text))
                            {
                                if (run["url"] is not null)
                                    Diagnostics.Add(new("textbox-link", $"Hyperlinked text needs rendering review: {path}.", false));
                                var name = model.TextFor(text);
                                string id;
                                do { id = "Localized Text " + ++index; }
                                while ((values ?? []).Any(v => v?["selector"]?["id"]?.ToString() == id));
                                if (values is null) { values = []; objects["values"] = values; }
                                values.Add(new JsonObject
                                {
                                    ["selector"] = new JsonObject { ["id"] = id },
                                    ["properties"] = new JsonObject { ["expr"] = MeasureBinding(name) }
                                });
                                run["value"] = new JsonObject
                                {
                                    ["propertyIdentifier"] = new JsonObject { ["objectName"] = "values", ["propertyName"] = "expr" },
                                    ["selector"] = new JsonObject { ["id"] = id }
                                };
                                Bindings++;
                            }
                            else if (run?["value"] is JsonObject bound)
                            {
                                if (bound["propertyIdentifier"]?["objectName"]?.ToString() != "values" ||
                                    bound["propertyIdentifier"]?["propertyName"]?.ToString() != "expr")
                                {
                                    Diagnostics.Add(new("textbox-binding", $"Unsupported dynamic textbox property identifier in {path}."));
                                    continue;
                                }
                                var id = bound["selector"]?["id"]?.ToString();
                                var binding = values?.FirstOrDefault(v => v?["selector"]?["id"]?.ToString() == id);
                                if (binding?["properties"]?["expr"] is JsonObject expr)
                                    RegisterExpression(expr, model, path);
                                else
                                    Diagnostics.Add(new("textbox-binding", $"Unresolved dynamic textbox selector in {path}."));
                            }
                        }
            }
            foreach (var kind in new[] { "title", "subTitle" })
            {
                var containers = visual["visualContainerObjects"] as JsonObject;
                var entries = containers?[kind] as JsonArray;
                if (entries is not null)
                    foreach (var entry in entries)
                        if (entry?["properties"]?["text"] is JsonObject text)
                            RegisterExpression(text, model, path);

                var hasText = entries?.Any(e =>
                {
                    var text = e?["properties"]?["text"];
                    var literal = text?["expr"]?["Literal"]?["Value"]?.ToString();
                    return text is not null && (literal is null || literal.Trim('\'', ' ', '\t', '\r', '\n').Length > 0);
                }) == true;
                if (hasText)
                {
                    if (AutomaticTextCharts.Contains(type) && AutomaticText(visual) is { } automatic)
                        foreach (var entry in entries!)
                            if (entry?["selector"] is null &&
                                entry?["properties"]?["text"]?["expr"]?["Measure"] is JsonObject bound &&
                                bound["Expression"]?["SourceRef"]?["Entity"] is JsonValue table &&
                                bound["Property"] is JsonValue name)
                                model.RegisterAutomaticText(table.GetValue<string>(), name.GetValue<string>(), automatic);
                    if (kind == "subTitle")
                    {
                        var subtitleVisibility = EffectiveProperty(visual, kind, "show");
                        if (subtitleVisibility is null)
                            Diagnostics.Add(new("subtitle-visibility",
                                $"Cannot establish the existing subtitle visibility in {path}. Configure it explicitly before localization."));
                        if (subtitleVisibility is JsonValue value && value.TryGetValue<bool>(out var visible))
                            foreach (var entry in entries!)
                                if (entry!["properties"]!["show"] is null)
                                    entry["properties"]!["show"] = new JsonObject
                                    {
                                        ["expr"] = new JsonObject { ["Literal"] = new JsonObject { ["Value"] = visible ? "true" : "false" } }
                                    };
                    }
                    continue;
                }
                var inheritedText = EffectiveProperty(visual, kind, "text");
                var shown = EffectiveProperty(visual, kind, "show");
                if (inheritedText is JsonValue inheritedScalar && inheritedScalar.TryGetValue<string>(out var literal) &&
                    !string.IsNullOrWhiteSpace(literal))
                {
                    SetText(visual, kind, model.TextFor(literal), false);
                    continue;
                }
                if (shown is JsonObject)
                {
                    Diagnostics.Add(new("dynamic-visibility", $"Cannot determine automatic {kind} visibility in {path}."));
                    continue;
                }
                if (shown?.GetValue<bool>() != true) continue;
                if (entries?.Any(e => e?["selector"] is not null) == true)
                {
                    Diagnostics.Add(new("automatic-text-selector", $"Conditional automatic {kind} formatting needs explicit text in {path}."));
                    continue;
                }
                if (!AutomaticTextCharts.Contains(type))
                {
                    // Field-derived card/slicer headers remain native and use model translations.
                    if (type.EndsWith("Chart", StringComparison.Ordinal))
                        Diagnostics.Add(new("unsupported-automatic-text", $"Automatic {kind} of {type} is not supported: {path}."));
                    continue;
                }
                var generated = AutomaticText(visual);
                if (generated is null)
                    Diagnostics.Add(new("automatic-text", $"Cannot derive automatic {kind} from the field projections in {path}."));
                else SetText(visual, kind, model.TextForAutomatic(generated), kind == "subTitle");
            }
        }
    }

    private static int RemoveRedundantFieldLabels(JsonNode? query, ModelDocument model)
    {
        var removed = 0;
        foreach (var role in (query?["queryState"] as JsonObject)?.ToList() ?? [])
            foreach (var projection in role.Value?["projections"] as JsonArray ?? [])
            {
                if (projection?["displayName"] is not JsonValue label ||
                    !label.TryGetValue<string>(out var displayName) ||
                    projection["field"] is not JsonObject field || field.Count != 1)
                    continue;
                var reference = field.First();
                if (reference.Key is not ("Column" or "Measure") ||
                    reference.Value?["Expression"]?["SourceRef"]?["Entity"]?.GetValue<string>() is not { } table ||
                    reference.Value?["Property"]?.GetValue<string>() is not { } property ||
                    !model.HasField(table, property, reference.Key) ||
                    displayName != model.Caption(table, property, reference.Key == "Measure"))
                    continue;
                projection.AsObject().Remove("displayName");
                removed++;
            }
        return removed;
    }

    private JsonNode? EffectiveProperty(JsonObject visual, string kind, string property)
    {
        JsonNode? value = null;
        var type = visual["visualType"]!.GetValue<string>();
        foreach (var theme in themes)
            foreach (var visualType in new[] { "*", type })
                foreach (var entry in theme["visualStyles"]?[visualType]?["*"]?[kind] as JsonArray ?? [])
                    if (entry?[property] is { } themed) value = themed;
        foreach (var entry in visual["visualContainerObjects"]?[kind] as JsonArray ?? [])
            if (entry?["selector"] is null && entry?["properties"]?[property] is { } local)
            {
                var literal = local["expr"]?["Literal"]?["Value"]?.GetValue<string>();
                value = literal switch
                {
                    "true" => JsonValue.Create(true),
                    "false" => JsonValue.Create(false),
                    _ => local
                };
            }
        return value;
    }

    private static AutomaticReportText? AutomaticText(JsonObject visual)
    {
        var query = visual["query"]?["queryState"];
        if (query is null) return null;
        var fields = new List<AutomaticTextField>();
        List<string>? Names(params string[] roles)
        {
            var placeholders = new List<string>();
            foreach (var projection in roles
            .SelectMany(role => query[role]?["projections"] as JsonArray ?? [])
            .Where(p => p?["active"]?.GetValue<bool>() != false))
            {
                var field = projection?["field"] as JsonObject;
                if (field is null || field.Count != 1) return null;
                var kind = field.First();
                if (kind.Key is not ("Measure" or "Column") ||
                    kind.Value?["Expression"]?["SourceRef"]?["Entity"]?.GetValue<string>() is not { } table ||
                    kind.Value?["Property"]?.GetValue<string>() is not { } property ||
                    projection?["nativeQueryRef"]?.GetValue<string>() is not { } label)
                    return null;
                var descriptor = new AutomaticTextField(table, property, kind.Key == "Measure", label);
                var index = fields.IndexOf(descriptor);
                if (index < 0) { index = fields.Count; fields.Add(descriptor); }
                var placeholder = "{field" + index + "}";
                if (!placeholders.Contains(placeholder)) placeholders.Add(placeholder);
            }
            return placeholders;
        }
        var values = Names("Y", "Y2");
        var categories = Names("Category", "Series");
        if (values is null || values.Count == 0 || categories is null) return null;
        return new(string.Join(" and ", values) +
            (categories.Count == 0 ? "" : " by " + string.Join(" and ", categories)), fields.ToArray());
    }

    private void RegisterExpression(JsonObject wrapper, ModelDocument model, string path)
    {
        if (wrapper["expr"]?["Literal"]?["Value"] is JsonValue literal &&
            literal.TryGetValue<string>(out var value) && value.StartsWith('\'') && value.EndsWith('\''))
        {
            var text = value[1..^1].Replace("''", "'", StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(text)) return;
            wrapper["expr"] = MeasureExpression(model.TextFor(text));
            Bindings++;
        }
        else if (wrapper["expr"]?["Measure"] is JsonObject measure &&
                 measure["Expression"]?["SourceRef"]?["Entity"] is JsonValue table &&
                 measure["Property"] is JsonValue name)
        {
            _ = model.ExistingText(table.GetValue<string>(), name.GetValue<string>());
        }
        else Diagnostics.Add(new("unsupported-report-expression", $"Unsupported authored text expression in {path}."));
    }

    private void SetText(JsonObject visual, string kind, string measure, bool explicitShow)
    {
        var containers = EnsureObject(visual, "visualContainerObjects");
        if (containers[kind] is not JsonArray entries)
        {
            entries = [];
            containers[kind] = entries;
        }
        if (entries.Count == 0) entries.Add(new JsonObject { ["properties"] = new JsonObject() });
        var properties = EnsureObject(entries[0]!.AsObject(), "properties");
        properties["text"] = MeasureBinding(measure);
        if (explicitShow)
            properties["show"] = new JsonObject { ["expr"] = new JsonObject { ["Literal"] = new JsonObject { ["Value"] = "true" } } };
        Bindings++;
    }

    public ItemDefinition Complete(ModelDocument model)
    {
        foreach (var (path, document) in documents)
        {
            RewriteAndValidate(document, model, [], path);
            if (!path.EndsWith("/visual.json", StringComparison.Ordinal)) continue;
            var source = JsonNode.Parse(original.Required(path).Text())!;
            if (!JsonNode.DeepEquals(source["position"], document["position"]) ||
                !JsonNode.DeepEquals(source["$schema"], document["$schema"]))
                throw new InvalidDataException($"Visual geometry or schema was changed: {path}.");
            var expectedQuery = source["visual"]?["query"]?.DeepClone();
            RewriteAndValidate(expectedQuery, model, [], path);
            _ = RemoveRedundantFieldLabels(expectedQuery, model);
            if (!JsonNode.DeepEquals(expectedQuery, document["visual"]?["query"]))
                throw new InvalidDataException($"Visual query changed beyond text-measure relocation or redundant label removal: {path}.");
        }
        var parts = original.Parts.Select(part =>
            documents.TryGetValue(part.Path, out var document) &&
            !JsonNode.DeepEquals(JsonNode.Parse(part.Text()), document)
                ? DefinitionPart.FromText(part.Path, document.ToJsonString(Json.Options) + "\n") : part).ToList();
        return new("PBIR", parts);
    }

    private void RewriteAndValidate(JsonNode? node, ModelDocument model, Dictionary<string, string> aliases, string path)
    {
        if (node is JsonArray array)
        {
            foreach (var child in array) RewriteAndValidate(child, model, aliases, path);
            return;
        }
        if (node is not JsonObject obj) return;
        if (obj["From"] is JsonArray from)
        {
            aliases = new(aliases, StringComparer.Ordinal);
            foreach (var source in from)
                if (source?["Name"] is JsonValue name && source["Entity"] is JsonValue entity)
                    aliases[name.GetValue<string>()] = entity.GetValue<string>();
        }
        foreach (var kind in new[] { "Measure", "Column", "Hierarchy" })
        {
            if (obj[kind] is not JsonObject field || field["Property"] is not JsonValue property ||
                field["Expression"]?["SourceRef"] is not JsonObject reference) continue;
            var table = reference["Entity"]?.GetValue<string>() ??
                        aliases.GetValueOrDefault(reference["Source"]?.GetValue<string>() ?? "");
            var name = property.GetValue<string>();
            if (table is null)
            {
                Diagnostics.Add(new("unresolved-reference", $"Unresolved field alias for {name} in {path}."));
                continue;
            }
            if (kind == "Measure" && model.Moves.TryGetValue((table, name), out var moved))
            {
                table = ModelDocument.TextTable;
                reference.Clear();
                reference["Entity"] = table;
                field["Property"] = moved;
                name = moved;
            }
            if (!model.HasField(table, name, kind))
                Diagnostics.Add(new("broken-reference", $"Missing {kind} {table}[{name}] in {path}."));
        }
        foreach (var pair in obj.ToList())
        {
            if (pair.Key is "queryRef" or "metadata" or "Name" && pair.Value is JsonValue scalar &&
                scalar.TryGetValue<string>(out var text))
                foreach (var ((table, measure), moved) in model.Moves)
                    if (text == table + "." + measure)
                        obj[pair.Key] = ModelDocument.TextTable + "." + moved;
            RewriteAndValidate(obj[pair.Key], model, aliases, path);
        }
    }

    private static JsonObject EnsureObject(JsonObject parent, string property)
    {
        if (parent[property] is JsonObject obj) return obj;
        var created = new JsonObject();
        parent[property] = created;
        return created;
    }

    public static JsonObject MeasureBinding(string name) => new() { ["expr"] = MeasureExpression(name) };
    private static JsonObject MeasureExpression(string name) => new()
    {
        ["Measure"] = new JsonObject
        {
            ["Expression"] = new JsonObject { ["SourceRef"] = new JsonObject { ["Entity"] = ModelDocument.TextTable } },
            ["Property"] = name
        }
    };
}
