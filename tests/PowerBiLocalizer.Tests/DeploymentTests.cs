using PowerBiLocalizer.Core;

namespace PowerBiLocalizer.Tests;

public sealed class DeploymentTests
{
    private static async Task<(MemoryFabric Fabric, Job Job)> Preview()
    {
        var fabric = new MemoryFabric();
        var job = new Job { Request = Fixtures.Request() };
        await new PlanBuilder(fabric, new StubTranslator(), new StubValidator()).BuildAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.PreviewReady, job.Status);
        return (fabric, job);
    }

    [Fact]
    public async Task Applies_model_then_targeted_refresh_then_report_and_restores_in_reverse_order()
    {
        var (fabric, job) = await Preview();
        var service = new DeploymentService(fabric);
        var checkpoints = new List<string>();
        await service.ApplyAsync(job, () =>
        {
            checkpoints.Add(string.Join(",", job.Items.Select(p => p.DeploymentState)));
            return Task.CompletedTask;
        }, default);
        Assert.Equal(JobStatus.Applied, job.Status);
        Assert.Equal(["write:SemanticModel", "refresh", "write:Report"], fabric.Operations);
        Assert.Contains(checkpoints, s => s.Contains("WritePending", StringComparison.Ordinal));
        Assert.All(job.Items, p => Assert.Equal("Verified", p.DeploymentState));
        fabric.Operations.Clear();
        await service.RestoreAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(JobStatus.Restored, job.Status);
        Assert.Equal(["write:Report", "write:SemanticModel"], fabric.Operations);
        foreach (var plan in job.Items)
            Assert.Equal(plan.Original.Fingerprint(), fabric.Items[plan.Item.Id].Definition.Fingerprint());
    }

    [Fact]
    public async Task Concurrent_change_is_detected_before_any_write()
    {
        var (fabric, job) = await Preview();
        var current = fabric.Items[Fixtures.ReportId];
        fabric.Items[Fixtures.ReportId] = (current.Item, current.Definition with
        {
            Parts = [.. current.Definition.Parts, DefinitionPart.FromText("definition/concurrent.json", "{}")]
        });
        await Assert.ThrowsAsync<ConflictException>(() => new DeploymentService(fabric).ApplyAsync(job, () => Task.CompletedTask, default));
        Assert.Empty(fabric.Operations);
    }

    [Fact]
    public async Task Partial_failure_preserves_checkpoints_and_can_be_restored()
    {
        var (fabric, job) = await Preview();
        fabric.FailReportWrite = true;
        var service = new DeploymentService(fabric);
        await Assert.ThrowsAsync<HttpRequestException>(() => service.ApplyAsync(job, () => Task.CompletedTask, default));
        Assert.Equal("Verified", job.Items.Single(p => p.Item.Type == "SemanticModel").DeploymentState);
        Assert.Equal("WritePending", job.Items.Single(p => p.Item.Type == "Report").DeploymentState);
        fabric.FailReportWrite = false;
        fabric.Operations.Clear();
        await service.RestoreAsync(job, () => Task.CompletedTask, default);
        Assert.Equal(["write:SemanticModel"], fabric.Operations);
        Assert.Equal(JobStatus.Restored, job.Status);
    }

    [Fact]
    public async Task Failed_refresh_does_not_publish_dependent_reports()
    {
        var (fabric, job) = await Preview();
        fabric.FailRefresh = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DeploymentService(fabric)
            .ApplyAsync(job, () => Task.CompletedTask, default));
        Assert.Equal(["write:SemanticModel", "refresh"], fabric.Operations);
        Assert.Equal("RefreshPending", job.Items.Single(p => p.Item.Type == "SemanticModel").DeploymentState);
        Assert.Equal("NotStarted", job.Items.Single(p => p.Item.Type == "Report").DeploymentState);
    }

    [Fact]
    public async Task Restore_never_overwrites_a_later_user_edit()
    {
        var (fabric, job) = await Preview();
        var service = new DeploymentService(fabric);
        await service.ApplyAsync(job, () => Task.CompletedTask, default);
        var current = fabric.Items[Fixtures.ReportId];
        fabric.Items[Fixtures.ReportId] = (current.Item, current.Definition with
        {
            Parts = [.. current.Definition.Parts, DefinitionPart.FromText("definition/user-edit.json", "{}")]
        });
        fabric.Operations.Clear();
        await Assert.ThrowsAsync<ConflictException>(() => service.RestoreAsync(job, () => Task.CompletedTask, default));
        Assert.Empty(fabric.Operations);
    }

    [Fact]
    public async Task Restore_preflights_models_before_reverting_any_report()
    {
        var (fabric, job) = await Preview();
        var service = new DeploymentService(fabric);
        await service.ApplyAsync(job, () => Task.CompletedTask, default);
        var current = fabric.Items[Fixtures.ModelId];
        fabric.Items[Fixtures.ModelId] = (current.Item, current.Definition with
        {
            Parts = [.. current.Definition.Parts, DefinitionPart.FromText("definition/later-edit.txt", "User edit")]
        });
        fabric.Operations.Clear();
        await Assert.ThrowsAsync<ConflictException>(() => service.RestoreAsync(job, () => Task.CompletedTask, default));
        Assert.Empty(fabric.Operations);
    }

    [Fact]
    public async Task Repository_supports_concurrent_polling_while_checkpoints_are_saved()
    {
        var root = Path.Combine(Path.GetTempPath(), "powerbi-localizer-concurrency-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new JobRepository(root);
            var job = new Job { Request = Fixtures.Request() };
            await repository.SaveAsync(job, default);
            var writer = Task.Run(async () =>
            {
                for (var index = 0; index < 30; index++) await repository.SaveAsync(job, default);
            });
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                for (var index = 0; index < 30; index++)
                    Assert.Equal(job.Id, (await repository.GetAsync(job.Id, default)).Id);
            }));
            await Task.WhenAll(readers.Append(writer));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Repository_persists_originals_candidates_and_write_intent()
    {
        var (_, job) = await Preview();
        var directory = Path.Combine(Path.GetTempPath(), "powerbi-localizer-store-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new JobRepository(directory);
            job.Status = JobStatus.Applying;
            job.Items[0].DeploymentState = "WritePending";
            await repository.SaveAsync(job, default);
            var copy = await new JobRepository(directory).GetAsync(job.Id, default);
            Assert.Equal(JobStatus.Applying, copy.Status);
            Assert.Equal("WritePending", copy.Items[0].DeploymentState);
            Assert.Equal(job.Items[0].Original.Fingerprint(), copy.Items[0].Original.Fingerprint());
            Assert.Equal(JobRepository.PreviewFingerprint(job), JobRepository.PreviewFingerprint(copy));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
