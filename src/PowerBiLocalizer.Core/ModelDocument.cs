using System.Text.Json.Nodes;
using JsonSerializer = System.Text.Json.JsonSerializer;
using System.Text.RegularExpressions;
using Microsoft.AnalysisServices.Tabular;
using TomJson = Microsoft.AnalysisServices.Tabular.JsonSerializer;

namespace PowerBiLocalizer.Core;

public sealed class ModelDocument : IDisposable
{
    public const string TextTable = "Report Text";
    private const string TableExpression = "ROW(\"Technical\", BLANK())";
    private const string AutomaticTextAnnotation = "PowerBiLocalizer.AutomaticText";
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "powerbi-localizer-" + Guid.NewGuid().ToString("N"));
    private readonly ItemDefinition original;
    private readonly LocalizationRequest request;
    private readonly JsonNode baseline;
    private readonly Dictionary<string, TextMeasure> texts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MetadataText> metadata = [];
    public Database Database { get; }
    public Model Model => Database.Model;
    public List<Diagnostic> Diagnostics { get; } = [];
    public Dictionary<(string Table, string Measure), string> Moves { get; } = [];
    public bool RequiresRefresh { get; private set; }
    public int TranslationCount { get; private set; }
    public int TextMeasureCount => texts.Count;

    public ModelDocument(ItemDefinition definition, LocalizationRequest request)
    {
        this.original = definition;
        this.request = request;
        definition.Validate();
        if (definition.Format != "TMDL")
            throw new InvalidDataException("Only TMDL semantic models are supported.");
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (var part in definition.Parts.Where(p => p.Path.StartsWith("definition/", StringComparison.Ordinal)))
            {
                var path = Path.Combine(scratch, part.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, part.Bytes());
            }
            Database = TmdlSerializer.DeserializeDatabaseFromFolder(Path.Combine(scratch, "definition"));
            baseline = JsonNode.Parse(TomJson.SerializeDatabase(Database))!;
            if (Model.Culture != request.SourceCulture)
                Diagnostics.Add(new("source-culture", $"Model culture {Model.Culture} differs from {request.SourceCulture}."));
            if (Model.Tables.Find(TextTable) is { } existing &&
                (existing.Columns.Count != 1 || existing.Columns[0].Name != "Technical" ||
                 existing.Partitions.Count != 1 ||
                 existing.Partitions[0].Source is not CalculatedPartitionSource source ||
                 Regex.Replace(source.Expression, @"\s+", "") != Regex.Replace(TableExpression, @"\s+", "") ||
                 existing.Measures.Any(m => TextExpression.Parse(m.Expression) is null)))
                throw new InvalidDataException("An incompatible Report Text table already exists; it will not be overwritten.");
        }
        catch
        {
            Directory.Delete(scratch, true);
            throw;
        }
    }

    public string Caption(string table, string property, bool measure)
    {
        var target = Model.Tables.Find(table);
        MetadataObject? obj = measure ? target?.Measures.Find(property) : target?.Columns.Find(property);
        return obj is null ? property : FindTranslation(request.SourceCulture, obj, TranslatedProperty.Caption) ?? property;
    }

    public bool HasField(string table, string property, string kind)
    {
        var target = Model.Tables.Find(table);
        return kind switch
        {
            "Measure" => target?.Measures.Find(property) is not null,
            "Column" => target?.Columns.Find(property) is not null,
            "Hierarchy" => target?.Hierarchies.Find(property) is not null,
            _ => false
        };
    }

    public string? ExistingText(string table, string name)
    {
        var measure = Model.Tables.Find(table)?.Measures.Find(name);
        if (measure is null || TextExpression.Parse(measure.Expression) is not { } parsed)
        {
            Diagnostics.Add(new("unsupported-text-expression", $"Cannot safely localize dynamic text {table}[{name}]."));
            return null;
        }
        Register(measure, parsed);
        return name;
    }

    public string TextFor(string source)
    {
        var registered = texts.Values.FirstOrDefault(t => t.Expression.Fallback == source);
        if (registered is not null) return registered.Measure.Name;
        foreach (var measure in Model.Tables.SelectMany(t => t.Measures).Where(m =>
                     m.Table.Name == TextTable || m.Name.Equals("TEXT", StringComparison.OrdinalIgnoreCase)))
        {
            if (TextExpression.Parse(measure.Expression) is { } parsed && parsed.Fallback == source)
            {
                Register(measure, parsed);
                return measure.Name;
            }
        }
        var name = "Text " + Json.Hash(source)[..16];
        if (Model.Tables.SelectMany(t => t.Measures).Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Generated measure name conflicts with {name}.");
        var created = new Measure { Name = name, Expression = TextExpression.Quote(source), IsHidden = true };
        EnsureTable().Measures.Add(created);
        Register(created, new(source, new(StringComparer.OrdinalIgnoreCase)));
        return name;
    }

    public string TextForAutomatic(AutomaticReportText definition)
    {
        var key = JsonSerializer.Serialize(definition, Json.Options);
        var existing = texts.Values.FirstOrDefault(t => t.Automatic is { } automatic &&
            JsonSerializer.Serialize(automatic.Definition, Json.Options) == key);
        if (existing is not null) return existing.Measure.Name;
        var name = "Text auto " + Json.Hash(key)[..16];
        if (Model.Tables.SelectMany(t => t.Measures).Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Generated measure name conflicts with {name}.");
        var created = new Measure { Name = name, Expression = TextExpression.Quote(definition.Source), IsHidden = true };
        EnsureTable().Measures.Add(created);
        Register(created, new(definition.Source, new(StringComparer.OrdinalIgnoreCase)));
        texts[TextTable + "\n" + name].Automatic = new(definition,
            new(definition.Template, new(StringComparer.OrdinalIgnoreCase)), created.Expression);
        return name;
    }

    public void RegisterAutomaticText(string table, string name, AutomaticReportText definition)
    {
        if (!texts.TryGetValue(table + "\n" + name, out var text)) return;
        if (text.Automatic is { } existing)
        {
            if (JsonSerializer.Serialize(existing.Definition, Json.Options) != JsonSerializer.Serialize(definition, Json.Options))
                Diagnostics.Add(new("automatic-text-conflict",
                    $"Generated text {table}[{name}] is shared by different field definitions."));
            return;
        }
        if (text.Measure.Annotations.Find(AutomaticTextAnnotation) is not null ||
            name != "Text " + Json.Hash(definition.Source)[..16] ||
            text.Expression.Fallback != definition.Source)
            return;
        text.Automatic = new(definition, new(definition.Template, new(StringComparer.OrdinalIgnoreCase)), text.Measure.Expression);
    }

    private Table EnsureTable()
    {
        if (Model.Tables.Find(TextTable) is { } existing) return existing;
        var table = new Table
        {
            Name = TextTable,
            IsHidden = true,
            Description = "Localized report text. This utility table contains no business data."
        };
        table.Partitions.Add(new Partition
        {
            Name = TextTable,
            Mode = ModeType.Import,
            Source = new CalculatedPartitionSource { Expression = TableExpression }
        });
        table.Columns.Add(new CalculatedTableColumn
        {
            Name = "Technical",
            SourceColumn = "[Technical]",
            DataType = DataType.String,
            IsHidden = true,
            IsNameInferred = false,
            IsDataTypeInferred = false,
            SummarizeBy = AggregateFunction.None
        });
        Model.Tables.Add(table);
        RequiresRefresh = true;
        return table;
    }

    private void Register(Measure measure, TextExpression expression)
    {
        var key = measure.Table.Name + "\n" + measure.Name;
        if (texts.ContainsKey(key)) return;
        var text = new TextMeasure(measure, expression);
        if (measure.Annotations.Find(AutomaticTextAnnotation) is { } annotation)
        {
            var automatic = JsonSerializer.Deserialize<AutomaticTextState>(annotation.Value, Json.Options)
                ?? throw new InvalidDataException($"Invalid automatic-text annotation for {measure.Name}.");
            if (automatic.Expression == measure.Expression) text.Automatic = automatic;
            else Diagnostics.Add(new("edited-automatic-text",
                $"Generated text {measure.Name} was edited manually; its expression is preserved instead of recomposed.", false));
        }
        texts.Add(key, text);
    }

    public void Prepare(TranslationCatalog catalog)
    {
        foreach (var measure in Model.Tables.SelectMany(t => t.Measures).ToList())
        {
            if ((measure.Table.Name == TextTable || measure.Name.Equals("TEXT", StringComparison.OrdinalIgnoreCase)) &&
                TextExpression.Parse(measure.Expression) is { } parsed)
                Register(measure, parsed);
        }
        if (texts.Count > 0)
        {
            var target = EnsureTable();
            target.IsHidden = true;
            foreach (var column in target.Columns) column.IsHidden = true;
            foreach (var text in texts.Values)
            {
                if (text.Measure.Table != target)
                {
                    var old = text.Measure;
                    if (target.Measures.Find(old.Name) is not null)
                        throw new InvalidDataException($"Duplicate text measure name: {old.Name}.");
                    var moved = old.Clone();
                    var translations = Model.Cultures.SelectMany(c => c.ObjectTranslations
                        .Where(t => ReferenceEquals(t.Object, old)).Select(t => (Culture: c, Translation: t))).ToList();
                    foreach (var (culture, translation) in translations)
                        culture.ObjectTranslations.Remove(translation);
                    Moves.Add((old.Table.Name, old.Name), moved.Name);
                    old.Table.Measures.Remove(old);
                    target.Measures.Add(moved);
                    foreach (var (culture, translation) in translations)
                        culture.ObjectTranslations.Add(new ObjectTranslation
                        {
                            Object = moved,
                            Property = translation.Property,
                            Value = translation.Value
                        });
                    text.Measure = moved;
                }
                text.Measure.IsHidden = true;
                var expression = text.Automatic?.Template ?? text.Expression;
                var missing = request.TargetCultures.Where(c => !expression.Translations.ContainsKey(c)).ToArray();
                text.Unit = catalog.Add(expression.Fallback,
                    text.Automatic is null ? "Report text" : "Automatic chart text / field placeholders", missing);
            }
        }
        foreach (var culture in request.TargetCultures.Prepend(request.SourceCulture))
            if (Model.Cultures.Find(culture) is null) Model.Cultures.Add(new Culture { Name = culture });
        foreach (var table in Model.Tables)
        {
            AddMetadata(catalog, table, table.Name, table.Description, null, $"Table {table.Name}");
            foreach (var column in table.Columns.Where(c => c.Type != ColumnType.RowNumber))
                AddMetadata(catalog, column, column.Name, column.Description, column.DisplayFolder,
                    $"Column {table.Name}[{column.Name}]");
            foreach (var measure in table.Measures.Where(m => !texts.Values.Any(t => ReferenceEquals(t.Measure, m))))
                AddMetadata(catalog, measure, measure.Name, measure.Description, measure.DisplayFolder,
                    $"Business measure {table.Name}[{measure.Name}]");
        }
        CheckQualifiedDependencies();
    }

    private void AddMetadata(TranslationCatalog catalog, MetadataObject obj, string caption,
        string? description, string? folder, string context)
    {
        foreach (var (property, source) in new[]
                 { (TranslatedProperty.Caption, caption), (TranslatedProperty.Description, description),
                     (TranslatedProperty.DisplayFolder, folder) })
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            var english = FindTranslation(request.SourceCulture, obj, property) ?? source;
            var missing = request.TargetCultures.Where(c => FindTranslation(c, obj, property) is null).ToArray();
            var unit = catalog.Add(english, context + " / " + property, missing);
            metadata.Add(new(obj, property, unit, missing));
            if (FindTranslation(request.SourceCulture, obj, property) is null)
                SetTranslation(request.SourceCulture, obj, property, english);
        }
    }

    private string? FindTranslation(string culture, MetadataObject obj, TranslatedProperty property) =>
        Model.Cultures.Find(culture)?.ObjectTranslations.FirstOrDefault(t =>
            ReferenceEquals(t.Object, obj) && t.Property == property)?.Value;

    private void SetTranslation(string culture, MetadataObject obj, TranslatedProperty property, string value)
    {
        Model.Cultures[culture].ObjectTranslations.Add(new ObjectTranslation
        {
            Object = obj,
            Property = property,
            Value = value
        });
        TranslationCount++;
    }

    public ItemDefinition Complete(TranslationCatalog catalog)
    {
        foreach (var entry in metadata)
            foreach (var culture in entry.MissingCultures)
                SetTranslation(culture, entry.Object, entry.Property, catalog.Get(entry.Unit, culture));
        foreach (var text in texts.Values)
        {
            if (text.Automatic is { } automatic)
            {
                foreach (var culture in request.TargetCultures.Where(c => !automatic.Template.Translations.ContainsKey(c)))
                    automatic.Template.Translations.Add(culture, catalog.Get(text.Unit!, culture));
                string CaptionFor(AutomaticTextField field, string culture)
                {
                    var table = Model.Tables.Find(field.Table);
                    MetadataObject? obj = field.IsMeasure ? table?.Measures.Find(field.Property) : table?.Columns.Find(field.Property);
                    if (obj is null) throw new InvalidDataException($"Automatic text refers to missing field {field.Table}[{field.Property}].");
                    return FindTranslation(culture, obj, TranslatedProperty.Caption) ??
                        (culture == request.SourceCulture ? field.Property :
                            throw new InvalidDataException($"Missing {culture} caption for {field.Table}[{field.Property}]."));
                }
                var fallback = automatic.Definition.Render(automatic.Definition.Template,
                    field => CaptionFor(field, request.SourceCulture));
                var translations = new Dictionary<string, string>(text.Expression.Translations, StringComparer.OrdinalIgnoreCase);
                foreach (var culture in request.TargetCultures)
                    translations[culture] = automatic.Definition.Render(automatic.Template.Evaluate(culture),
                        field => CaptionFor(field, culture));
                text.Expression = new(fallback, translations);
                text.Measure.Expression = text.Expression.ToDax();
                var annotation = text.Measure.Annotations.Find(AutomaticTextAnnotation);
                if (annotation is null)
                {
                    annotation = new Annotation { Name = AutomaticTextAnnotation };
                    text.Measure.Annotations.Add(annotation);
                }
                annotation.Value = JsonSerializer.Serialize(automatic with { Expression = text.Measure.Expression },
                    new System.Text.Json.JsonSerializerOptions(Json.Options) { WriteIndented = false });
            }
            var missing = request.TargetCultures.Where(c => !text.Expression.Translations.ContainsKey(c)).ToList();
            foreach (var culture in missing)
                text.Expression.Translations.Add(culture, catalog.Get(text.Unit!, culture));
            if (missing.Count > 0)
                text.Measure.Expression = text.Expression.ToDax();
            foreach (var culture in request.TargetCultures)
                if (TextExpression.Parse(text.Measure.Expression)?.Evaluate(culture) != text.Expression.Evaluate(culture))
                    throw new InvalidDataException("Text expression validation failed.");
            if (TextExpression.Parse(text.Measure.Expression)?.Evaluate("unsupported-language") != text.Expression.Fallback)
                throw new InvalidDataException("English fallback validation failed.");
        }
        VerifyPreservation();
        var output = Path.Combine(scratch, "output");
        TmdlSerializer.SerializeDatabaseToFolder(Database, output);
        var parts = original.Parts.Where(p => !p.Path.StartsWith("definition/", StringComparison.Ordinal) ||
                                              !p.Path.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
        {
            var path = "definition/" + Path.GetRelativePath(output, file).Replace('\\', '/');
            var replacement = new DefinitionPart(path, Convert.ToBase64String(File.ReadAllBytes(file)));
            parts.RemoveAll(p => p.Path == path);
            parts.Add(replacement);
        }
        var result = new ItemDefinition("TMDL", parts);
        result.Validate();
        using var roundTrip = new ModelDocument(result, request);
        if (!JsonNode.DeepEquals(JsonNode.Parse(TomJson.SerializeDatabase(Database)),
                JsonNode.Parse(TomJson.SerializeDatabase(roundTrip.Database))))
            throw new InvalidDataException("TMDL round-trip changed model metadata.");
        return result;
    }

    private void VerifyPreservation()
    {
        JsonNode Normalize(JsonNode node)
        {
            var copy = node.DeepClone();
            var model = copy["model"]!.AsObject();
            model.Remove("cultures");
            var tables = model["tables"]!.AsArray();
            foreach (var table in tables.ToList())
            {
                if (table!["name"]!.GetValue<string>() == TextTable) { tables.Remove(table); continue; }
                if (table["measures"] is not JsonArray measures) continue;
                foreach (var measure in measures.ToList())
                    if (Moves.ContainsKey((table["name"]!.GetValue<string>(), measure!["name"]!.GetValue<string>())))
                        measures.Remove(measure);
                if (measures.Count == 0) table.AsObject().Remove("measures");
            }
            return copy;
        }
        if (!JsonNode.DeepEquals(Normalize(baseline), Normalize(JsonNode.Parse(TomJson.SerializeDatabase(Database))!)))
            throw new InvalidDataException("Localization changed unrelated model metadata or business calculations.");
    }

    private void CheckQualifiedDependencies()
    {
        static IEnumerable<(string Path, string Text)> Expressions(JsonNode? node, string path)
        {
            if (node is JsonArray array)
                foreach (var (child, index) in array.Select((child, index) => (child, index)))
                    foreach (var found in Expressions(child, path + "/" + index)) yield return found;
            if (node is not JsonObject obj) yield break;
            foreach (var (key, value) in obj)
            {
                if (key is "expression" or "filterExpression" or "formatStringExpression" or "detailRowsExpression")
                {
                    if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                        yield return (path + "/" + key, text);
                    else if (value is JsonArray lines && lines.All(n => n is JsonValue))
                        yield return (path + "/" + key, string.Join("\n", lines.Select(n => n!.GetValue<string>())));
                }
                foreach (var found in Expressions(value, path + "/" + key)) yield return found;
            }
        }
        foreach (var (table, measure) in Moves.Keys)
        {
            var quoted = "'" + table.Replace("'", "''", StringComparison.Ordinal) + "'";
            var bracketed = "[" + measure.Replace("]", "]]", StringComparison.Ordinal) + "]";
            foreach (var expression in Expressions(baseline, ""))
            {
                var withoutStrings = Regex.Replace(expression.Text, "\"(?:[^\"]|\"\")*\"|//[^\\r\\n]*|/\\*[\\s\\S]*?\\*/",
                    " ", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                if (Regex.IsMatch(withoutStrings, $@"(?:{Regex.Escape(quoted)}|(?<![\w']){Regex.Escape(table)})\s*{Regex.Escape(bracketed)}",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                    Diagnostics.Add(new("qualified-dax-dependency",
                        $"Moving {table}[{measure}] requires adapting a qualified model expression at {expression.Path}."));
            }
            if (Model.Perspectives.Any(p => p.PerspectiveTables.Find(table)?.PerspectiveMeasures.Find(measure) is not null))
                Diagnostics.Add(new("perspective-measure-move", $"Moving {table}[{measure}] requires adapting a perspective."));
        }
    }

    public void Dispose()
    {
        Database.Dispose();
        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
    }

    private sealed class TextMeasure(Measure measure, TextExpression expression)
    {
        public Measure Measure { get; set; } = measure;
        public TextExpression Expression { get; set; } = expression;
        public TranslationUnit? Unit { get; set; }
        public AutomaticTextState? Automatic { get; set; }
    }
    private sealed record AutomaticTextState(AutomaticReportText Definition, TextExpression Template, string Expression);
    private sealed record MetadataText(MetadataObject Object, TranslatedProperty Property,
        TranslationUnit Unit, string[] MissingCultures);
}
