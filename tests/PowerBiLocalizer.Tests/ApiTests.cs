using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PowerBiLocalizer.Api;
using PowerBiLocalizer.Core;

namespace PowerBiLocalizer.Tests;

public sealed class ApiTests
{
    [Fact]
    public async Task HTTP_chain_previews_applies_downloads_backups_and_restores()
    {
        await using var factory = new Factory();
        using var http = factory.CreateClient();
        var health = await http.GetFromJsonAsync<JsonObject>("/health");
        Assert.Equal("ok", health!["status"]!.ToString());
        var created = await http.PostAsJsonAsync("/jobs", Fixtures.Request());
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
        await WaitFor(http, id, "PreviewReady");
        Assert.Empty(factory.Fabric.Operations);
        var preview = await http.GetFromJsonAsync<JsonObject>($"/jobs/{id}/preview");
        var token = preview!["previewFingerprint"]!.ToString();
        var mismatch = await http.PostAsJsonAsync($"/jobs/{id}/apply", new ApplyRequest("incorrect"));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        var applied = await http.PostAsJsonAsync($"/jobs/{id}/apply", new ApplyRequest(token));
        Assert.Equal(HttpStatusCode.Accepted, applied.StatusCode);
        await WaitFor(http, id, "Applied");
        var duplicate = await http.PostAsJsonAsync($"/jobs/{id}/apply", new ApplyRequest(token));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var bundle = new MemoryStream(await http.GetByteArrayAsync($"/jobs/{id}/bundle"));
        using var zip = new ZipArchive(bundle);
        Assert.NotNull(zip.GetEntry($"original/{Fixtures.ModelId}/definition/model.tmdl"));
        Assert.NotNull(zip.GetEntry($"candidate/{Fixtures.ReportId}/{Fixtures.VisualPath}"));
        Assert.NotNull(zip.GetEntry("job.json"));
        var restored = await http.PostAsJsonAsync($"/jobs/{id}/restore", new RestoreRequest(token));
        Assert.Equal(HttpStatusCode.Accepted, restored.StatusCode);
        await WaitFor(http, id, "Restored");
    }

    [Fact]
    public async Task HTTP_reports_validation_errors_and_unknown_jobs()
    {
        await using var factory = new Factory();
        using var http = factory.CreateClient();
        var invalid = await http.PostAsJsonAsync("/jobs", Fixtures.Request() with { TargetCultures = ["fr"] });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("Invalid target culture", await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var unknown = await http.GetAsync("/jobs/" + Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var noCultures = await http.PostAsJsonAsync("/jobs", new { workspaceId = Guid.NewGuid(), targetCultures = (string[]?)null });
        Assert.Equal(HttpStatusCode.BadRequest, noCultures.StatusCode);
    }

    [Fact]
    public async Task Restart_marks_interrupted_write_for_attention_without_retrying_it()
    {
        await using var factory = new Factory();
        var job = new Job { Request = Fixtures.Request(), Status = JobStatus.Applying };
        var original = Fixtures.Model();
        job.Items.Add(new(new(Fixtures.ModelId, "Model", "SemanticModel"), original, original)
        {
            DeploymentState = "WritePending"
        });
        await new JobRepository(Path.Combine(factory.Root, "jobs")).SaveAsync(job, default);
        using var http = factory.CreateClient();
        await WaitFor(http, job.Id, "NeedsAttention");
        Assert.Empty(factory.Fabric.Operations);
    }

    private static async Task WaitFor(HttpClient http, Guid id, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            using var response = await http.GetAsync($"/jobs/{id}", timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            Assert.True(response.IsSuccessStatusCode, body);
            var result = JsonNode.Parse(body)!.AsObject();
            var status = result!["status"]!.ToString();
            if (status == expected) return;
            Assert.False(status is "Failed" or "Blocked" or "NeedsAttention", result.ToJsonString());
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "powerbi-localizer-api-test-" + Guid.NewGuid().ToString("N"));
        public MemoryFabric Fabric { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<LocalStorage>(_ => new LocalStorage(Root)));
                services.Replace(ServiceDescriptor.Singleton<IFabricClient>(Fabric));
                services.Replace(ServiceDescriptor.Singleton<ITranslator>(new StubTranslator()));
                services.Replace(ServiceDescriptor.Singleton<IReportValidator>(new StubValidator()));
            });
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
