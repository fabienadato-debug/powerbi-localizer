using System.Text.Json.Nodes;
using Microsoft.AnalysisServices.Tabular;
using PowerBiLocalizer.Core;

namespace PowerBiLocalizer.Tests;

public sealed class EngineTests
{
    [Theory]
    [InlineData("fr-FR", "Chiffre d'affaires")]
    [InlineData("es-ES", "Ingresos")]
    [InlineData("it-IT", "Ricavi")]
    [InlineData("pl-PL", "Przychody")]
    [InlineData("en-US", "Revenue")]
    [InlineData("de-DE", "Revenue")]
    public async Task Localizes_text_and_falls_back_to_English(string culture, string expected)
    {
        var fabric = new MemoryFabric();
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(fabric, new StubTranslator(), new StubValidator()).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        using var model = new ModelDocument(job.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, job.Request);
        var utility = model.Model.Tables[ModelDocument.TextTable];
        Assert.True(utility.IsHidden);
        Assert.All(utility.Columns, c => Assert.True(c.IsHidden));
        var measure = Assert.Single(utility.Measures);
        Assert.True(measure.IsHidden);
        Assert.Equal(expected, TextExpression.Parse(measure.Expression)!.Evaluate(culture));
        Assert.Equal(5, model.Model.Cultures.Count);
        Assert.Equal("SUM('Sales'[Amount])", model.Model.Tables["Sales"].Measures["Revenue"].Expression);
        Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", model.Model.Tables["Sales"].Measures["Revenue"].LineageTag);
        var report = job.Items.Single(p => p.Item.Type == "Report");
        Assert.Equal(2, report.ReportBindings);
        var visual = JsonNode.Parse(report.Candidate.Required(Fixtures.VisualPath).Text())!;
        Assert.Equal("Report Text", visual["visual"]!["visualContainerObjects"]!["title"]![0]!["properties"]!["text"]!["expr"]!["Measure"]!["Expression"]!["SourceRef"]!["Entity"]!.GetValue<string>());
        Assert.DoesNotContain("\"value\": \"Revenue\"", report.Candidate.Required(Fixtures.VisualPath).Text(), StringComparison.Ordinal);
        Assert.Equal(report.Original.Required("StaticResources/image.png"), report.Candidate.Required("StaticResources/image.png"));
        Assert.Equal(report.Original.Required("definition/pages/sales01/page.json"), report.Candidate.Required("definition/pages/sales01/page.json"));
    }

    [Fact]
    public async Task Second_run_is_idempotent_and_does_not_call_translator()
    {
        var fabric = new MemoryFabric();
        var translator = new StubTranslator();
        var builder = new PlanBuilder(fabric, translator, new StubValidator());
        var first = new Job { Request = Fixtures.Request() };
        await builder.BuildAsync(first, () => Task.CompletedTask, default);
        foreach (var plan in first.Items) fabric.Items[plan.Item.Id] = (plan.Item, plan.Candidate);
        var second = new Job { Request = Fixtures.Request() };
        await builder.BuildAsync(second, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, second.Status);
        Assert.Equal(1, translator.Calls);
        Assert.All(second.Items, p => Assert.False(p.Changed));
    }

    [Fact]
    public async Task Moves_TEXT_preserving_lineage_annotations_and_existing_translation()
    {
        var model = Fixtures.Model(database =>
        {
            var text = new Measure
            {
                Name = "TEXT",
                Expression = """SWITCH(USERCULTURE(), "fr-FR", "Traduction existante", "Revenue")""",
                LineageTag = "cccccccc-cccc-cccc-cccc-cccccccccccc"
            };
            text.Annotations.Add(new Annotation { Name = "Owner", Value = "Existing" });
            database.Model.Tables["Sales"].Measures.Add(text);
            var culture = new Culture { Name = "fr-FR" };
            database.Model.Cultures.Add(culture);
            culture.ObjectTranslations.Add(new ObjectTranslation { Object = text, Property = TranslatedProperty.Caption, Value = "Texte existant" });
            culture.ObjectTranslations.Add(new ObjectTranslation { Object = database.Model.Tables["Sales"], Property = TranslatedProperty.Caption, Value = "Ventes existantes" });
        });
        var report = Fixtures.Report(document =>
        {
            document["visual"]!["visualContainerObjects"]!["title"]![0]!["properties"]!["text"] =
                JsonNode.Parse("""{"expr":{"Measure":{"Expression":{"SourceRef":{"Entity":"Sales"}},"Property":"TEXT"}}}""");
        });
        var fabric = new MemoryFabric(model, report);
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(fabric, new StubTranslator(), new StubValidator()).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        using var after = new ModelDocument(job.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, job.Request);
        Assert.Null(after.Model.Tables["Sales"].Measures.Find("TEXT"));
        var moved = after.Model.Tables[ModelDocument.TextTable].Measures["TEXT"];
        Assert.Equal("cccccccc-cccc-cccc-cccc-cccccccccccc", moved.LineageTag);
        Assert.Equal("Existing", moved.Annotations["Owner"].Value);
        Assert.Equal("Traduction existante", TextExpression.Parse(moved.Expression)!.Evaluate("fr-FR"));
        Assert.Contains(after.Model.Cultures["fr-FR"].ObjectTranslations, t => ReferenceEquals(t.Object, moved) && t.Value == "Texte existant");
        Assert.Contains(after.Model.Cultures["fr-FR"].ObjectTranslations, t => t.Value == "Ventes existantes");
        Assert.Equal(1, job.Items.Single(p => p.Item.Type == "SemanticModel").MovedMeasures);
    }

    [Fact]
    public async Task Unsupported_dynamic_text_blocks_before_LLM_or_writes()
    {
        var report = Fixtures.Report(document =>
            document["visual"]!["visualContainerObjects"]!["title"]![0]!["properties"]!["text"] =
                JsonNode.Parse("""{"expr":{"Measure":{"Expression":{"SourceRef":{"Entity":"Sales"}},"Property":"Revenue"}}}"""));
        var fabric = new MemoryFabric(report: report);
        var translator = new StubTranslator();
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(fabric, translator, new StubValidator()).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.Blocked, job.Status);
        Assert.Contains(job.Diagnostics, d => d.Code == "unsupported-text-expression" && d.Blocking);
        Assert.Equal(0, translator.Calls);
        Assert.Empty(fabric.Operations);
    }

    [Theory]
    [InlineData("clusteredColumnChart")]
    [InlineData("pieChart")]
    [InlineData("donutChart")]
    public async Task Inherited_automatic_subtitle_becomes_explicit_dynamic_measure(string visualType)
    {
        var fabric = new MemoryFabric(report: Fixtures.Report(document =>
        {
            Fixtures.Chart(document);
            document["visual"]!["visualType"] = visualType;
        }, theme: true));
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(fabric, new StubTranslator(), new StubValidator()).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        var report = job.Items.Single(p => p.Item.Type == "Report").Candidate;
        var visual = JsonNode.Parse(report.Required(Fixtures.VisualPath).Text())!;
        var subtitle = visual["visual"]!["visualContainerObjects"]!["subTitle"]![0]!["properties"]!;
        Assert.Equal("true", subtitle["show"]!["expr"]!["Literal"]!["Value"]!.GetValue<string>());
        using var model = new ModelDocument(job.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, job.Request);
        var name = subtitle["text"]!["expr"]!["Measure"]!["Property"]!.GetValue<string>();
        Assert.Equal("Revenue by Color", TextExpression.Parse(model.Model.Tables[ModelDocument.TextTable].Measures[name].Expression)!.Fallback);
    }

    [Theory]
    [InlineData("en-US", " by ")]
    [InlineData("fr-FR", " par ")]
    [InlineData("es-ES", " por ")]
    [InlineData("it-IT", " per ")]
    [InlineData("pl-PL", " wedlug ")]
    [InlineData("de-DE", " by ")]
    public async Task Automatic_subtitle_uses_exact_model_captions_including_English_fallback(string culture, string connector)
    {
        var original = Fixtures.Model(database =>
        {
            foreach (var language in Fixtures.Request().TargetCultures.Prepend("en-US"))
            {
                var translated = new Culture { Name = language };
                database.Model.Cultures.Add(translated);
                foreach (var obj in new MetadataObject[] { database.Model.Tables["Sales"].Measures["Revenue"],
                             database.Model.Tables["Sales"].Columns["Color"] })
                    translated.ObjectTranslations.Add(new ObjectTranslation
                    {
                        Object = obj,
                        Property = TranslatedProperty.Caption,
                        Value = language + (obj is Measure ? " exact measure" : " exact column")
                    });
            }
        });
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(original, Fixtures.Report(Fixtures.Chart, theme: true)),
            new StubTranslator(), new StubValidator()).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        using var model = new ModelDocument(job.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, job.Request);
        var subtitle = Assert.Single(model.Model.Tables[ModelDocument.TextTable].Measures,
            measure => measure.Name.StartsWith("Text auto ", StringComparison.Ordinal));
        var languageForCaption = culture == "de-DE" ? "en-US" : culture;
        Assert.Equal(languageForCaption + " exact measure" + connector + languageForCaption + " exact column",
            TextExpression.Parse(subtitle.Expression)!.Evaluate(culture));
    }

    [Fact]
    public async Task Legacy_generated_subtitle_is_repaired_without_renaming_or_changing_authored_text()
    {
        const string source = "Revenue by Color";
        var name = "Text " + Core.Json.Hash(source)[..16];
        var original = Fixtures.Model(database =>
        {
            var table = new Table { Name = ModelDocument.TextTable, IsHidden = true };
            table.Columns.Add(new CalculatedTableColumn
            {
                Name = "Technical",
                SourceColumn = "[Technical]",
                DataType = DataType.String,
                IsHidden = true
            });
            table.Partitions.Add(new Partition
            {
                Name = ModelDocument.TextTable,
                Mode = ModeType.Import,
                Source = new CalculatedPartitionSource { Expression = "ROW(\"Technical\", BLANK())" }
            });
            var expression = """SWITCH(USERCULTURE(), "fr-FR", "Bad Revenue par Color", "de-DE", "Keep external culture", "Revenue by Color")""";
            table.Measures.Add(new Measure
            {
                Name = name,
                Expression = expression,
                IsHidden = true,
                LineageTag = "cccccccc-cccc-cccc-cccc-cccccccccccc"
            });
            table.Measures.Add(new Measure { Name = "Authored Subtitle", Expression = expression, IsHidden = true });
            database.Model.Tables.Add(table);
            var french = new Culture { Name = "fr-FR" };
            database.Model.Cultures.Add(french);
            french.ObjectTranslations.Add(new ObjectTranslation
            {
                Object = database.Model.Tables["Sales"].Columns["Color"],
                Property = TranslatedProperty.Caption,
                Value = "Existing authoritative caption"
            });
        });
        var report = Fixtures.Report(document =>
        {
            Fixtures.Chart(document);
            document["visual"]!["visualContainerObjects"] = JsonNode.Parse("""
                {
                  "title":[{"properties":{"text":{"expr":{"Measure":{"Expression":{"SourceRef":{"Entity":"Report Text"}},"Property":"Authored Subtitle"}}}}}],
                  "subTitle":[{"properties":{"show":{"expr":{"Literal":{"Value":"true"}}},"text":{"expr":{"Measure":{"Expression":{"SourceRef":{"Entity":"Report Text"}},"Property":"Legacy"}}}}}]
                }
                """);
            document["visual"]!["visualContainerObjects"]!["subTitle"]![0]!["properties"]!["text"]!["expr"]!["Measure"]!["Property"] = name;
        });
        var fabric = new MemoryFabric(original, report);
        var translator = new StubTranslator();
        var builder = new PlanBuilder(fabric, translator, new StubValidator());
        var first = new Job { Request = Fixtures.Request() };
        await builder.BuildAsync(first, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, first.Status);
        var candidate = first.Items.Single(p => p.Item.Type == "SemanticModel").Candidate;
        using var after = new ModelDocument(candidate, first.Request);
        var repaired = after.Model.Tables[ModelDocument.TextTable].Measures[name];
        Assert.Equal("cccccccc-cccc-cccc-cccc-cccccccccccc", repaired.LineageTag);
        Assert.Equal("Chiffre d'affaires par Existing authoritative caption",
            TextExpression.Parse(repaired.Expression)!.Evaluate("fr-FR"));
        Assert.Equal("Keep external culture", TextExpression.Parse(repaired.Expression)!.Evaluate("de-DE"));
        Assert.Equal("Bad Revenue par Color",
            TextExpression.Parse(after.Model.Tables[ModelDocument.TextTable].Measures["Authored Subtitle"].Expression)!.Evaluate("fr-FR"));
        Assert.False(first.Items.Single(p => p.Item.Type == "Report").Changed);
        foreach (var plan in first.Items) fabric.Items[plan.Item.Id] = (plan.Item, plan.Candidate);
        var second = new Job { Request = Fixtures.Request() };
        await builder.BuildAsync(second, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, second.Status);
        Assert.All(second.Items, plan => Assert.False(plan.Changed));
        Assert.Equal(1, translator.Calls);
    }

    [Fact]
    public async Task Automatic_subtitle_follows_later_caption_edits_without_another_LLM_call()
    {
        var fabric = new MemoryFabric(report: Fixtures.Report(Fixtures.Chart, theme: true));
        var translator = new StubTranslator();
        var builder = new PlanBuilder(fabric, translator, new StubValidator());
        var first = new Job { Request = Fixtures.Request() };
        await builder.BuildAsync(first, () => Task.CompletedTask, default);
        foreach (var plan in first.Items) fabric.Items[plan.Item.Id] = (plan.Item, plan.Candidate);
        using var model = new ModelDocument(fabric.Items[Fixtures.ModelId].Definition, first.Request);
        var caption = model.Model.Cultures["fr-FR"].ObjectTranslations.Single(t =>
            ReferenceEquals(t.Object, model.Model.Tables["Sales"].Columns["Color"]) &&
            t.Property == TranslatedProperty.Caption);
        caption.Value = "Updated caption {field0}";
        var catalog = new TranslationCatalog();
        model.Prepare(catalog);
        Assert.False(catalog.HasWork);
        fabric.Items[Fixtures.ModelId] = (fabric.Items[Fixtures.ModelId].Item, model.Complete(catalog));
        var second = new Job { Request = Fixtures.Request() };
        await builder.BuildAsync(second, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, second.Status);
        using var after = new ModelDocument(second.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, second.Request);
        var subtitle = Assert.Single(after.Model.Tables[ModelDocument.TextTable].Measures,
            measure => measure.Name.StartsWith("Text auto ", StringComparison.Ordinal));
        Assert.Equal("Chiffre d'affaires par Updated caption {field0}",
            TextExpression.Parse(subtitle.Expression)!.Evaluate("fr-FR"));
        Assert.Equal(1, translator.Calls);
    }

    [Fact]
    public async Task Manually_edited_generated_subtitle_is_preserved_and_reported()
    {
        var first = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(report: Fixtures.Report(Fixtures.Chart, theme: true)),
            new StubTranslator(), new StubValidator()).BuildAsync(first, () => Task.CompletedTask, default);
        using var model = new ModelDocument(first.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, first.Request);
        var subtitle = Assert.Single(model.Model.Tables[ModelDocument.TextTable].Measures,
            measure => measure.Name.StartsWith("Text auto ", StringComparison.Ordinal));
        var edited = TextExpression.Parse(subtitle.Expression)!;
        edited.Translations["fr-FR"] = "User-authored replacement";
        subtitle.Expression = edited.ToDax();
        var expected = subtitle.Expression;
        var catalog = new TranslationCatalog();
        model.Prepare(catalog);
        Assert.False(catalog.HasWork);
        var candidate = model.Complete(catalog);
        using var after = new ModelDocument(candidate, first.Request);
        Assert.Equal(expected, after.Model.Tables[ModelDocument.TextTable].Measures[subtitle.Name].Expression);
        Assert.Contains(model.Diagnostics, diagnostic => diagnostic.Code == "edited-automatic-text" && !diagnostic.Blocking);
    }

    [Fact]
    public void Identical_native_labels_for_different_fields_do_not_share_an_automatic_measure()
    {
        using var model = new ModelDocument(Fixtures.Model(), Fixtures.Request());
        var first = new AutomaticReportText("{field0}",
            [new("Sales", "Color", false, "Same label")]);
        var second = new AutomaticReportText("{field0}",
            [new("Sales", "Amount", false, "Same label")]);
        Assert.NotEqual(model.TextForAutomatic(first), model.TextForAutomatic(second));
        Assert.Equal(model.TextForAutomatic(first), model.TextForAutomatic(first));
    }

    [Theory]
    [InlineData("Missing fields")]
    [InlineData("{field0} by {field0}")]
    public void Automatic_text_rejects_lost_or_duplicated_field_placeholders(string translated)
    {
        var definition = new AutomaticReportText("{field0} by {field1}",
            [new("Sales", "Revenue", true, "Revenue"), new("Sales", "Color", false, "Color")]);
        Assert.Throws<InvalidDataException>(() => definition.Render(translated, item => item.SourceLabel));
        Assert.Equal("Color: Revenue", definition.Render("{field1}: {field0}", item => item.SourceLabel));
    }

    [Fact]
    public async Task Broken_field_reference_blocks_deployment()
    {
        var report = Fixtures.Report(document =>
        {
            Fixtures.Chart(document);
            document["visual"]!["query"]!["queryState"]!["Y"]!["projections"]![0]!["field"]!["Measure"]!["Property"] = "Missing";
        });
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(report: report), new StubTranslator(), new StubValidator())
            .BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.Blocked, job.Status);
        Assert.Contains(job.Diagnostics, d => d.Code == "broken-reference");
    }

    [Theory]
    [InlineData("Color")]
    [InlineData("Color1")]
    public async Task Redundant_field_labels_use_model_translations_without_changing_query_identifiers(string nativeQueryRef)
    {
        var original = Fixtures.Report(document =>
        {
            Fixtures.Chart(document);
            var projection = document["visual"]!["query"]!["queryState"]!["Category"]!["projections"]![0]!;
            projection["displayName"] = "Color";
            projection["nativeQueryRef"] = nativeQueryRef;
        });
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(report: original), new StubTranslator(), new StubValidator())
            .BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        Assert.Contains(job.Diagnostics, diagnostic => diagnostic.Code == "redundant-field-labels" && !diagnostic.Blocking);
        var candidate = job.Items.Single(plan => plan.Item.Type == "Report").Candidate;
        var document = JsonNode.Parse(candidate.Required(Fixtures.VisualPath).Text())!;
        var query = document["visual"]!["query"]!;
        var projection = query["queryState"]!["Category"]!["projections"]![0]!;
        Assert.Null(projection["displayName"]);
        Assert.Equal(nativeQueryRef, projection["nativeQueryRef"]!.GetValue<string>());
        var expected = JsonNode.Parse(original.Required(Fixtures.VisualPath).Text())!["visual"]!["query"]!;
        expected["queryState"]!["Category"]!["projections"]![0]!.AsObject().Remove("displayName");
        Assert.True(JsonNode.DeepEquals(expected, query));
    }

    [Fact]
    public async Task Custom_field_label_is_not_removed_or_silently_overwritten()
    {
        var original = Fixtures.Report(document =>
        {
            Fixtures.Chart(document);
            document["visual"]!["query"]!["queryState"]!["Category"]!["projections"]![0]!["displayName"] = "Custom business label";
        });
        var translator = new StubTranslator();
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(report: original), translator, new StubValidator())
            .BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.Blocked, job.Status);
        Assert.Contains(job.Diagnostics, diagnostic => diagnostic.Code == "field-label-override" && diagnostic.Blocking);
        Assert.Equal(0, translator.Calls);
        Assert.False(job.Items.Single(plan => plan.Item.Type == "Report").Changed);
    }

    [Fact]
    public async Task Qualified_business_DAX_dependency_blocks_move_without_rewriting_calculations()
    {
        var original = Fixtures.Model(database =>
        {
            database.Model.Tables["Sales"].Measures.Add(new Measure { Name = "TEXT", Expression = "\"Revenue\"" });
            database.Model.Tables["Sales"].Measures.Add(new Measure { Name = "Business Caption", Expression = "'Sales'[TEXT] & FORMAT([Revenue], \"0\")" });
        });
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(model: original), new StubTranslator(), new StubValidator())
            .BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.Blocked, job.Status);
        Assert.Contains(job.Diagnostics, d => d.Code == "qualified-dax-dependency");
    }

    [Fact]
    public async Task New_PBIR_errors_block_but_baseline_findings_remain_visible()
    {
        var validator = new StubValidator
        {
            Findings = [new("baseline/slicer", "Existing slicer issue", false), new("regression/schema", "New invalid binding")]
        };
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(), new StubTranslator(), validator).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.Blocked, job.Status);
        Assert.Equal(2, job.Diagnostics.Count(d => d.Code.StartsWith("baseline/", StringComparison.Ordinal) || d.Code.StartsWith("regression/", StringComparison.Ordinal)));
    }

    [Fact]
    public void Quotes_commas_unicode_and_newlines_round_trip_in_DAX()
    {
        const string text = "L'offre \"Premium\", Łódź\n第二行";
        var expression = new TextExpression(text, new() { ["fr-FR"] = "Offre \"spéciale\", été" });
        var parsed = TextExpression.Parse(expression.ToDax())!;
        Assert.Equal(text, parsed.Fallback);
        Assert.Equal(expression.Evaluate("fr-FR"), parsed.Evaluate("fr-FR"));
        Assert.Null(TextExpression.Parse("""FORMAT([Revenue], "0")"""));
        Assert.Null(TextExpression.Parse("""SWITCH(USERCULTURE(), "fr-FR", [Dynamic], "English")"""));
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("definition\\model.tmdl")]
    [InlineData("C:/outside.json")]
    [InlineData("/absolute.json")]
    public void Rejects_unsafe_definition_paths(string path) =>
        Assert.Throws<InvalidDataException>(() => new ItemDefinition("PBIR", [DefinitionPart.FromText(path, "{}")]).Validate());

    [Fact]
    public async Task Reuses_existing_named_text_and_does_not_move_unrelated_literal_business_measure()
    {
        var original = Fixtures.Model(database =>
        {
            database.Model.Tables["Sales"].Measures.Add(new Measure { Name = "Existing Heading", Expression = "\"Revenue\"" });
            database.Model.Tables["Sales"].Measures.Add(new Measure { Name = "Currency Code", Expression = "\"USD\"" });
        });
        var report = Fixtures.Report(document =>
            document["visual"]!["visualContainerObjects"]!["title"]![0]!["properties"]!["text"] =
                JsonNode.Parse("""{"expr":{"Measure":{"Expression":{"SourceRef":{"Entity":"Sales"}},"Property":"Existing Heading"}}}"""));
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(model: original, report: report), new StubTranslator(), new StubValidator())
            .BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        using var model = new ModelDocument(job.Items.Single(p => p.Item.Type == "SemanticModel").Candidate, job.Request);
        Assert.Equal("Existing Heading", Assert.Single(model.Model.Tables[ModelDocument.TextTable].Measures).Name);
        Assert.Equal("\"USD\"", model.Model.Tables["Sales"].Measures["Currency Code"].Expression);
    }

    [Fact]
    public async Task Translating_a_hidden_subtitle_keeps_it_hidden_and_explicit()
    {
        var original = Fixtures.Report(document =>
            document["visual"]!["visualContainerObjects"]!["subTitle"] = JsonNode.Parse("""
                [{"properties":{"show":{"expr":{"Literal":{"Value":"false"}}},"text":{"expr":{"Literal":{"Value":"'Revenue'"}}}}}]
                """));
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(new MemoryFabric(report: original), new StubTranslator(), new StubValidator())
            .BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        var report = JsonNode.Parse(job.Items.Single(p => p.Item.Type == "Report").Candidate.Required(Fixtures.VisualPath).Text())!;
        var subtitle = report["visual"]!["visualContainerObjects"]!["subTitle"]![0]!["properties"]!;
        Assert.Equal("false", subtitle["show"]!["expr"]!["Literal"]!["Value"]!.ToString());
        Assert.NotNull(subtitle["text"]!["expr"]!["Measure"]);
    }

    [Fact]
    public async Task Actual_PBIR_CLI_accepts_generated_bindings_without_regressions()
    {
        var original = Fixtures.Report();
        using var model = new ModelDocument(Fixtures.Model(), Fixtures.Request());
        var report = new ReportDocument(original);
        report.Collect(model);
        var catalog = new TranslationCatalog();
        model.Prepare(catalog);
        catalog.Accept(await new StubTranslator().TranslateAsync(catalog.Units, Fixtures.Request(), default), Fixtures.Request());
        _ = model.Complete(catalog);
        var candidate = report.Complete(model);
        var findings = await new PbirValidator().ValidateAsync(original, candidate, default);
        Assert.DoesNotContain(findings, d => d.Blocking);
        Assert.DoesNotContain(findings, d => d.Code.StartsWith("regression/", StringComparison.Ordinal));
    }
}
