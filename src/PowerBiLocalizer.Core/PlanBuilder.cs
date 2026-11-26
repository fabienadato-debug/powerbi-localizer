namespace PowerBiLocalizer.Core;

public interface IReportValidator
{
    Task<IReadOnlyList<Diagnostic>> ValidateAsync(ItemDefinition original, ItemDefinition candidate,
        CancellationToken cancellationToken);
}

public sealed class PlanBuilder(IFabricClient fabric, ITranslator translator, IReportValidator validator)
{
    public async Task BuildAsync(Job job, Func<Task> checkpoint, CancellationToken cancellationToken)
    {
        var models = new Dictionary<Guid, ModelDocument>();
        try
        {
            var items = await fabric.ListItemsAsync(job.Request.WorkspaceId, cancellationToken);
            if (items.Count == 0)
                job.Diagnostics.Add(new("empty-workspace", "No reports or semantic models were found."));
            foreach (var item in items.OrderBy(i => i.Type == "SemanticModel" ? 0 : 1).ThenBy(i => i.Id))
            {
                var original = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, item, cancellationToken);
                job.Items.Add(new(item, original, original));
                await checkpoint();
                if (item.Type == "SemanticModel") models.Add(item.Id, new(original, job.Request));
            }
            var reports = new Dictionary<Guid, (ReportDocument Report, ModelDocument Model)>();
            foreach (var plan in job.Items.Where(p => p.Item.Type == "Report"))
            {
                var report = new ReportDocument(plan.Original);
                if (!models.TryGetValue(report.ModelId(), out var model))
                {
                    job.Diagnostics.Add(new("external-model",
                        $"Report {plan.Item.DisplayName} uses a model outside this workspace. No cross-workspace writes are permitted."));
                    continue;
                }
                reports.Add(plan.Item.Id, (report, model));
            }
            foreach (var (report, model) in reports.Values) report.DiscoverExistingText(model);
            foreach (var (report, model) in reports.Values) report.Collect(model);
            var catalog = new TranslationCatalog();
            foreach (var model in models.Values) model.Prepare(catalog);
            job.Diagnostics.AddRange(models.Values.SelectMany(m => m.Diagnostics));
            job.Diagnostics.AddRange(reports.Values.SelectMany(r => r.Report.Diagnostics));
            job.Diagnostics = job.Diagnostics.Distinct().ToList();
            if (job.Diagnostics.Any(d => d.Blocking))
            {
                job.Status = JobStatus.Blocked;
                return;
            }
            if (catalog.HasWork)
                catalog.Accept(await translator.TranslateAsync(catalog.Units, job.Request, cancellationToken), job.Request);
            for (var index = 0; index < job.Items.Count; index++)
            {
                var plan = job.Items[index];
                if (models.TryGetValue(plan.Item.Id, out var model))
                {
                    var candidate = model.Complete(catalog);
                    job.Items[index] = plan with
                    {
                        Candidate = candidate,
                        RequiresRefresh = model.RequiresRefresh,
                        MetadataTranslations = model.TranslationCount,
                        TextMeasures = model.TextMeasureCount,
                        MovedMeasures = model.Moves.Count
                    };
                    if (model.Moves.Count > 0)
                        job.Diagnostics.Add(new("workspace-boundary",
                            $"{model.Moves.Count} text measures move in {plan.Item.DisplayName}. " +
                            "Only references in this workspace were inventoried; external consumers are not covered.", false));
                }
            }
            foreach (var (id, (report, model)) in reports)
            {
                var index = job.Items.FindIndex(p => p.Item.Id == id);
                var original = job.Items[index].Original;
                var candidate = report.Complete(model);
                job.Items[index] = job.Items[index] with { Candidate = candidate, ReportBindings = report.Bindings };
                job.Diagnostics.AddRange(report.Diagnostics);
                job.Diagnostics.AddRange(await validator.ValidateAsync(original, candidate, cancellationToken));
            }
            job.Diagnostics.Add(new("runtime-validation",
                "Offline DAX structure, cultures, fallback and PBIR references were checked. " +
                "Actual locale-specific DAX execution and browser rendering still require live validation.", false));
            job.Diagnostics.Add(new("native-page-tabs",
                "Native page-tab names and navigation remain unchanged; DAX cannot localize native page tabs.", false));
            job.Diagnostics = job.Diagnostics.Distinct().ToList();
            job.Status = job.Diagnostics.Any(d => d.Blocking) ? JobStatus.Blocked : JobStatus.PreviewReady;
        }
        finally
        {
            foreach (var model in models.Values) model.Dispose();
        }
    }
}
