using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using PowerBiLocalizer.Api;
using PowerBiLocalizer.Core;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});
builder.Services.AddSingleton(services => new LocalStorage(
    services.GetRequiredService<IConfiguration>()["Localizer:DataDirectory"] ??
    Path.Combine(services.GetRequiredService<IHostEnvironment>().ContentRootPath, "App_Data")));
var foundry = builder.Configuration.GetSection("Foundry").Get<FoundryOptions>() ?? new();
builder.Services.AddSingleton(foundry);
builder.Services.AddSingleton<IAccessTokens>(new AzureAccessTokens(new DefaultAzureCredential()));
builder.Services.AddHttpClient("fabric", client => client.BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("powerbi", client => client.BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("foundry", client => client.Timeout = TimeSpan.FromMinutes(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IFabricClient>(services => new FabricClient(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("fabric"),
    services.GetRequiredService<IHttpClientFactory>().CreateClient("powerbi"),
    services.GetRequiredService<IAccessTokens>()));
builder.Services.AddSingleton<ITranslator>(services => new CachedTranslator(
    new FoundryTranslator(services.GetRequiredService<IHttpClientFactory>().CreateClient("foundry"),
        services.GetRequiredService<IAccessTokens>(), foundry),
    Path.Combine(services.GetRequiredService<LocalStorage>().Root, "translations"),
    foundry.Endpoint + "|" + foundry.Deployment + "|" + foundry.CacheVersion));
builder.Services.AddSingleton(services => new JobRepository(
    Path.Combine(services.GetRequiredService<LocalStorage>().Root, "jobs")));
builder.Services.AddSingleton<IReportValidator, PbirValidator>();
builder.Services.AddSingleton<PlanBuilder>();
builder.Services.AddSingleton<DeploymentService>();
builder.Services.AddSingleton<JobWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<JobWorker>());

var app = builder.Build();
app.Use(async (context, next) =>
{
    var ip = context.Connection.RemoteIpAddress;
    if (ip is not null && !IPAddress.IsLoopback(ip))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    try { await next(context); }
    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or ConflictException or InvalidDataException)
    {
        var status = ex switch
        {
            KeyNotFoundException => 404,
            ConflictException => 409,
            InvalidDataException => 422,
            _ => 400
        };
        await Results.Problem(ex.Message, statusCode: status).ExecuteAsync(context);
    }
});
app.MapGet("/health", () => Results.Ok(new { status = "ok", mode = "local-single-user" }));
app.MapPost("/jobs", async (LocalizationRequest request, JobWorker worker, CancellationToken ct) =>
{
    var job = await worker.CreateAsync(request, ct);
    return Results.Accepted($"/jobs/{job.Id}", new { job.Id, job.Status });
});
app.MapGet("/jobs/{id:guid}", async (Guid id, JobRepository repository, CancellationToken ct) =>
    Results.Ok(View(await repository.GetAsync(id, ct))));
app.MapGet("/jobs/{id:guid}/preview", async (Guid id, JobRepository repository, CancellationToken ct) =>
{
    var job = await repository.GetAsync(id, ct);
    return Results.Ok(new
    {
        job.Id,
        job.Status,
        previewFingerprint = JobRepository.PreviewFingerprint(job),
        job.Diagnostics,
        job.Error,
        items = job.Items.Select(p => new
        {
            p.Item,
            p.Changed,
            p.RequiresRefresh,
            p.MetadataTranslations,
            p.TextMeasures,
            p.ReportBindings,
            p.MovedMeasures,
            parts = p.Original.Parts.Select(x => x.Path).Union(p.Candidate.Parts.Select(x => x.Path)).Order()
                .Where(path => p.Original.Parts.SingleOrDefault(x => x.Path == path)?.Payload !=
                               p.Candidate.Parts.SingleOrDefault(x => x.Path == path)?.Payload)
        })
    });
});
app.MapPost("/jobs/{id:guid}/apply", async (Guid id, ApplyRequest request, JobWorker worker, CancellationToken ct) =>
{
    await worker.ApplyAsync(id, request, ct);
    return Results.Accepted($"/jobs/{id}");
});
app.MapPost("/jobs/{id:guid}/restore", async (Guid id, RestoreRequest request, JobWorker worker, CancellationToken ct) =>
{
    await worker.RestoreAsync(id, request, ct);
    return Results.Accepted($"/jobs/{id}");
});
app.MapGet("/jobs/{id:guid}/bundle", async (Guid id, JobRepository repository, CancellationToken ct) =>
{
    var job = await repository.GetAsync(id, ct);
    var buffer = new MemoryStream();
    using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
    {
        await using (var manifest = zip.CreateEntry("job.json").Open())
            await JsonSerializer.SerializeAsync(manifest, View(job), PowerBiLocalizer.Core.Json.Options, ct);
        foreach (var plan in job.Items)
            foreach (var (version, definition) in new[] { ("original", plan.Original), ("candidate", plan.Candidate) })
                foreach (var part in definition.Parts)
                {
                    await using var entry = zip.CreateEntry($"{version}/{plan.Item.Id}/{part.Path}").Open();
                    await entry.WriteAsync(part.Bytes(), ct);
                }
    }
    buffer.Position = 0;
    return Results.File(buffer, "application/zip", $"localization-{id}.zip");
});
app.Run();

static object View(Job job) => new
{
    job.Id,
    job.Status,
    job.CreatedAt,
    job.UpdatedAt,
    job.Error,
    job.Diagnostics,
    job.Request.WorkspaceId,
    job.Request.SourceCulture,
    job.Request.TargetCultures,
    previewFingerprint = JobRepository.PreviewFingerprint(job),
    items = job.Items.Select(p => new
    {
        p.Item,
        p.Changed,
        p.DeploymentState,
        p.RequiresRefresh,
        p.MetadataTranslations,
        p.TextMeasures,
        p.ReportBindings,
        p.MovedMeasures
    })
};

public partial class Program;
