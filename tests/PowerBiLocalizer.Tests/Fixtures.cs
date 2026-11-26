using System.Text.Json.Nodes;
using Microsoft.AnalysisServices.Tabular;
using PowerBiLocalizer.Core;

namespace PowerBiLocalizer.Tests;

internal static class Fixtures
{
    public static readonly Guid ModelId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid ReportId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static LocalizationRequest Request() => new() { WorkspaceId = Guid.Parse("33333333-3333-3333-3333-333333333333") };

    public static ItemDefinition Model(Action<Database>? configure = null)
    {
        using var database = new Database
        {
            Name = "Fixture",
            ID = "Fixture",
            CompatibilityLevel = 1600,
            Model = new Model { Culture = "en-US", DefaultPowerBIDataSourceVersion = PowerBIDataSourceVersion.PowerBI_V3 }
        };
        var table = new Table { Name = "Sales", Description = "Sales transactions", LineageTag = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa" };
        table.Partitions.Add(new Partition
        {
            Name = "Sales",
            Mode = ModeType.Import,
            Source = new MPartitionSource { Expression = "let Source = #table(type table [Amount=number, Color=text], {{10, \"Blue\"}}) in Source" }
        });
        table.Columns.Add(new DataColumn { Name = "Amount", SourceColumn = "Amount", DataType = DataType.Decimal, Description = "Sale amount" });
        table.Columns.Add(new DataColumn { Name = "Color", SourceColumn = "Color", DataType = DataType.String });
        table.Measures.Add(new Measure
        {
            Name = "Revenue",
            Expression = "SUM('Sales'[Amount])",
            FormatString = "#,0.00",
            Description = "Total sales",
            DisplayFolder = "Commercial\\Revenue",
            LineageTag = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
        });
        database.Model.Tables.Add(table);
        configure?.Invoke(database);
        var scratch = Path.Combine(Path.GetTempPath(), "powerbi-localizer-fixture-" + Guid.NewGuid().ToString("N"));
        try
        {
            TmdlSerializer.SerializeDatabaseToFolder(database, scratch);
            var parts = Directory.EnumerateFiles(scratch, "*", SearchOption.AllDirectories)
                .Select(file => new DefinitionPart("definition/" + Path.GetRelativePath(scratch, file).Replace('\\', '/'),
                    Convert.ToBase64String(File.ReadAllBytes(file)))).ToList();
            parts.Add(DefinitionPart.FromText("definition.pbism",
                """{"version":"4.2","settings":{"qnaEnabled":true}}"""));
            parts.Add(DefinitionPart.FromText(".platform", """{"metadata":{"type":"SemanticModel"}}"""));
            return new("TMDL", parts);
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    public static ItemDefinition Report(Action<JsonObject>? configureVisual = null, bool theme = false)
    {
        var visual = JsonNode.Parse("""
        {
          "$schema":"https://developer.microsoft.com/json-schemas/fabric/item/report/definition/visualContainer/2.9.0/schema.json",
          "name":"heading01",
          "position":{"x":20,"y":20,"z":0,"height":80,"width":500},
          "visual":{
            "visualType":"textbox",
            "objects":{"general":[{"properties":{"paragraphs":[{"textRuns":[{"value":"Revenue","textStyle":{"fontSize":"24px","color":"#000000"}}]}]}}]},
            "visualContainerObjects":{"title":[{"properties":{"show":{"expr":{"Literal":{"Value":"true"}}},"text":{"expr":{"Literal":{"Value":"'Revenue'"}}}}}]}
          }
        }
        """)!.AsObject();
        configureVisual?.Invoke(visual);
        var report = JsonNode.Parse("""
        {
          "$schema":"https://developer.microsoft.com/json-schemas/fabric/item/report/definition/report/3.3.0/schema.json"
        }
        """)!.AsObject();
        if (theme)
        {
            report["themeCollection"] = JsonNode.Parse("""{"baseTheme":{"name":"Fixture","type":"SharedResources","reportVersionAtImport":{"visual":"2.2.0","report":"3.0.0","page":"2.0.0"}}}""");
            report["resourcePackages"] = JsonNode.Parse("""[{"name":"SharedResources","type":"SharedResources","items":[{"name":"Fixture","path":"BaseThemes/Fixture.json","type":"BaseTheme"}]}]""");
        }
        List<DefinitionPart> parts =
        [
            DefinitionPart.FromText("definition.pbir", $$$$"""
                {"$schema":"https://developer.microsoft.com/json-schemas/fabric/item/report/definitionProperties/2.0.0/schema.json",
                 "version":"4.0","datasetReference":{"byConnection":{"connectionString":"semanticmodelid={{{{ModelId}}}}"}}}
                """),
            DefinitionPart.FromText("definition/report.json", report.ToJsonString()),
            DefinitionPart.FromText("definition/version.json", """
                {"$schema":"https://developer.microsoft.com/json-schemas/fabric/item/report/definition/versionMetadata/1.0.0/schema.json","version":"2.0.0"}
                """),
            DefinitionPart.FromText("definition/pages/pages.json", """
                {"$schema":"https://developer.microsoft.com/json-schemas/fabric/item/report/definition/pagesMetadata/1.0.0/schema.json","pageOrder":["sales01"],"activePageName":"sales01"}
                """),
            DefinitionPart.FromText("definition/pages/sales01/page.json", """
                {"$schema":"https://developer.microsoft.com/json-schemas/fabric/item/report/definition/page/2.1.0/schema.json","name":"sales01","displayName":"Sales","displayOption":"FitToPage","height":720,"width":1280}
                """),
            DefinitionPart.FromText(VisualPath, visual.ToJsonString())
        ];
        if (theme)
            parts.Add(DefinitionPart.FromText("StaticResources/SharedResources/BaseThemes/Fixture.json", """
                {"name":"Fixture","visualStyles":{"*":{"*":{"title":[{"show":true}],"subTitle":[{"show":true}]}}}}
                """));
        parts.Add(new("StaticResources/image.png", Convert.ToBase64String([137, 80, 78, 71])));
        return new("PBIR", parts);
    }

    public const string VisualPath = "definition/pages/sales01/visuals/heading01/visual.json";

    public static void Chart(JsonObject document)
    {
        var visual = document["visual"]!.AsObject();
        visual["visualType"] = "clusteredColumnChart";
        visual.Remove("objects");
        visual["query"] = JsonNode.Parse("""
            {"queryState":{
              "Category":{"projections":[{"field":{"Column":{"Expression":{"SourceRef":{"Entity":"Sales"}},"Property":"Color"}},"queryRef":"Sales.Color","nativeQueryRef":"Color"}]},
              "Y":{"projections":[{"field":{"Measure":{"Expression":{"SourceRef":{"Entity":"Sales"}},"Property":"Revenue"}},"queryRef":"Sales.Revenue","nativeQueryRef":"Revenue"}]}
            }}
            """);
    }
}

internal sealed class StubTranslator : ITranslator
{
    public int Calls { get; private set; }
    public Task<IReadOnlyList<TranslationValue>> TranslateAsync(IReadOnlyList<TranslationUnit> texts,
        LocalizationRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        IReadOnlyList<TranslationValue> result = texts.SelectMany(text => request.TargetCultures.Select(culture =>
            new TranslationValue(text.Id, culture, text.Context == "Automatic chart text / field placeholders"
                ? text.Source.Replace(" by ", culture switch
                {
                    "fr-FR" => " par ",
                    "es-ES" => " por ",
                    "it-IT" => " per ",
                    "pl-PL" => " wedlug ",
                    _ => " by "
                }, StringComparison.Ordinal)
                : text.Source == "Revenue" ? culture switch
                {
                    "fr-FR" => "Chiffre d'affaires",
                    "es-ES" => "Ingresos",
                    "it-IT" => "Ricavi",
                    "pl-PL" => "Przychody",
                    _ => text.Source
                } : text.Source + " (" + culture + ")"))).ToList();
        return Task.FromResult(result);
    }
}

internal sealed class StubValidator : IReportValidator
{
    public List<Diagnostic> Findings { get; set; } = [];
    public Task<IReadOnlyList<Diagnostic>> ValidateAsync(ItemDefinition original, ItemDefinition candidate,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Diagnostic>>(Findings);
}

internal sealed class MemoryFabric : IFabricClient
{
    public Dictionary<Guid, (FabricItem Item, ItemDefinition Definition)> Items { get; } = [];
    public List<string> Operations { get; } = [];
    public bool FailReportWrite { get; set; }
    public bool FailRefresh { get; set; }
    public MemoryFabric(ItemDefinition? model = null, ItemDefinition? report = null)
    {
        Items.Add(Fixtures.ModelId, (new(Fixtures.ModelId, "Model", "SemanticModel"), model ?? Fixtures.Model()));
        Items.Add(Fixtures.ReportId, (new(Fixtures.ReportId, "Report", "Report"), report ?? Fixtures.Report()));
    }
    public Task<IReadOnlyList<FabricItem>> ListItemsAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<FabricItem>>(Items.Values.Select(p => p.Item).ToList());
    public Task<ItemDefinition> GetDefinitionAsync(Guid workspaceId, FabricItem item, CancellationToken cancellationToken) =>
        Task.FromResult(Items[item.Id].Definition);
    public Task UpdateDefinitionAsync(Guid workspaceId, FabricItem item, ItemDefinition definition, CancellationToken cancellationToken)
    {
        Operations.Add("write:" + item.Type);
        if (FailReportWrite && item.Type == "Report") throw new HttpRequestException("Simulated report failure.");
        Items[item.Id] = (item, definition);
        return Task.CompletedTask;
    }
    public Task RefreshTextTableAsync(Guid workspaceId, Guid modelId, CancellationToken cancellationToken)
    {
        Operations.Add("refresh");
        if (FailRefresh) throw new InvalidOperationException("Simulated refresh failure.");
        return Task.CompletedTask;
    }
}
