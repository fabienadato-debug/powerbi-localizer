using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PowerBiLocalizer.Core;

namespace PowerBiLocalizer.Tests;

public sealed class ConnectorTests
{
    private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body, Core.Json.Options), Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task Fabric_handles_pagination_LRO_result_and_requested_format()
    {
        var operation = Guid.NewGuid();
        var calls = new List<string>();
        var polls = 0;
        using var handler = new Handler(async request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            calls.Add(request.Method + " " + path);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (path.Contains("/items", StringComparison.Ordinal))
                return path.Contains("continuationToken", StringComparison.Ordinal)
                    ? Reply(new { value = new[] { new { id = Fixtures.ReportId, displayName = "Report", type = "Report" } } })
                    : Reply(new { value = new[] { new { id = Fixtures.ModelId, displayName = "Model", type = "SemanticModel" } }, continuationToken = "next page" });
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("getDefinition?format=PBIR", path, StringComparison.Ordinal);
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri($"https://api.fabric.microsoft.com/v1/operations/{operation}");
                accepted.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return accepted;
            }
            if (path.EndsWith("/result", StringComparison.Ordinal)) return Reply(new { definition = Fixtures.Report() });
            await Task.Yield();
            return Reply(new { status = ++polls == 1 ? "Running" : "Succeeded" });
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var pbi = new HttpClient(new Handler(_ => Task.FromResult(Reply(new { }))))
        { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        var tokens = new Tokens();
        var client = new FabricClient(http, pbi, tokens, (_, _) => Task.CompletedTask);
        var items = await client.ListItemsAsync(Fixtures.Request().WorkspaceId, default);
        Assert.Equal(2, items.Count);
        var definition = await client.GetDefinitionAsync(Fixtures.Request().WorkspaceId, items.Single(i => i.Type == "Report"), default);
        Assert.Equal(Fixtures.Report().Fingerprint(), definition.Fingerprint());
        Assert.Single(calls, c => c.StartsWith("POST", StringComparison.Ordinal));
        Assert.All(tokens.Scopes, s => Assert.Equal(FabricClient.FabricScope, s));
    }

    [Theory]
    [InlineData("wabi-west-us3-a-primary-redirect.analysis.windows.net")]
    [InlineData("unrelated.example")]
    public async Task Fabric_uses_canonical_operation_id_without_sending_tokens_to_tracking_hosts(string trackingHost)
    {
        var operation = Guid.NewGuid();
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal("api.fabric.microsoft.com", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Post)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri($"https://{trackingHost}/v1/operations/{operation}");
                accepted.Headers.Add("x-ms-operation-id", operation.ToString());
                return Task.FromResult(accepted);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/result", StringComparison.Ordinal))
            {
                Assert.Equal($"/v1/operations/{operation}/result", request.RequestUri.AbsolutePath);
                return Task.FromResult(Reply(new { definition = Fixtures.Report() }));
            }
            Assert.Equal($"/v1/operations/{operation}", request.RequestUri.AbsolutePath);
            return Task.FromResult(Reply(new { status = "Succeeded" }));
        }))
        { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var pbi = new HttpClient { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        var client = new FabricClient(http, pbi, new Tokens(), (_, _) => Task.CompletedTask);
        var definition = await client.GetDefinitionAsync(Fixtures.Request().WorkspaceId,
            new(Fixtures.ReportId, "Report", "Report"), default);
        Assert.Equal(Fixtures.Report().Fingerprint(), definition.Fingerprint());
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Fabric_rejects_malformed_operation_ids_before_polling()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.Location = new Uri("https://api.fabric.microsoft.com/v1/operations/otherwise-valid");
            accepted.Headers.Add("x-ms-operation-id", "../invalid");
            return Task.FromResult(accepted);
        }))
        { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var pbi = new HttpClient { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        var client = new FabricClient(http, pbi, new Tokens(), (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetDefinitionAsync(Fixtures.Request().WorkspaceId,
            new(Fixtures.ReportId, "Report", "Report"), default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Update_sends_all_parts_except_platform_and_refresh_uses_distinct_audience()
    {
        var original = Fixtures.Model();
        var scopes = new Tokens();
        var refreshCount = 0;
        using var fabric = new HttpClient(new Handler(async request =>
        {
            var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var parts = payload.RootElement.GetProperty("definition").GetProperty("parts");
            Assert.Equal(original.Parts.Count - 1, parts.GetArrayLength());
            Assert.DoesNotContain(parts.EnumerateArray(), p => p.GetProperty("path").GetString() == ".platform");
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var powerBi = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("Report Text", payload.RootElement.GetProperty("objects")[0].GetProperty("table").GetString());
                Assert.Equal(1, payload.RootElement.GetProperty("objects").GetArrayLength());
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri(request.RequestUri!.AbsoluteUri + "/" + Guid.NewGuid());
                return accepted;
            }
            refreshCount++;
            return Reply(new { status = "Completed" });
        }))
        { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        var client = new FabricClient(fabric, powerBi, scopes, (_, _) => Task.CompletedTask);
        await client.UpdateDefinitionAsync(Fixtures.Request().WorkspaceId, new(Fixtures.ModelId, "Model", "SemanticModel"), original, default);
        await client.RefreshTextTableAsync(Fixtures.Request().WorkspaceId, Fixtures.ModelId, default);
        Assert.Equal(1, refreshCount);
        Assert.Equal(FabricClient.FabricScope, scopes.Scopes[0]);
        Assert.All(scopes.Scopes.Skip(1), s => Assert.Equal(FabricClient.PowerBiScope, s));
    }

    [Theory]
    [InlineData("wabi-west-us3-a-primary-redirect.analysis.windows.net")]
    [InlineData("unrelated.example")]
    public async Task Refresh_uses_scoped_request_id_without_sending_tokens_to_tracking_hosts(string trackingHost)
    {
        var refresh = Guid.NewGuid();
        Uri? expected = null;
        var calls = 0;
        var tokens = new Tokens();
        using var fabric = new HttpClient { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var powerBi = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal("api.powerbi.com", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Post)
            {
                expected = new Uri(request.RequestUri.AbsoluteUri + "/" + refresh);
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri(
                    $"https://{trackingHost}{request.RequestUri.AbsolutePath}/{refresh}?ignored=true");
                return Task.FromResult(accepted);
            }
            Assert.Equal(expected, request.RequestUri);
            return Task.FromResult(Reply(new { status = "Completed" }));
        }))
        { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        await new FabricClient(fabric, powerBi, tokens, (_, _) => Task.CompletedTask)
            .RefreshTextTableAsync(Fixtures.Request().WorkspaceId, Fixtures.ModelId, default);
        Assert.Equal(2, calls);
        Assert.All(tokens.Scopes, scope => Assert.Equal(FabricClient.PowerBiScope, scope));
    }

    [Theory]
    [InlineData("https://unrelated.example/operation")]
    [InlineData("https://api.powerbi.com/v1.0/myorg/refreshes/not-a-uuid")]
    public async Task Refresh_rejects_malformed_tracking_identifiers_without_repeating_the_write(string location)
    {
        var calls = 0;
        using var fabric = new HttpClient { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var powerBi = new HttpClient(new Handler(_ =>
        {
            calls++;
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.Location = new Uri(location);
            return Task.FromResult(accepted);
        }))
        { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new FabricClient(fabric, powerBi, new Tokens(), (_, _) => Task.CompletedTask)
                .RefreshTextTableAsync(Fixtures.Request().WorkspaceId, Fixtures.ModelId, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Does_not_retry_an_ambiguous_failed_write_or_follow_foreign_tracking_URL()
    {
        var calls = 0;
        using var fabric = new HttpClient(new Handler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }))
        { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var powerBi = new HttpClient { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        var client = new FabricClient(fabric, powerBi, new Tokens(), (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.UpdateDefinitionAsync(Fixtures.Request().WorkspaceId,
            new(Fixtures.ReportId, "Report", "Report"), Fixtures.Report(), default));
        Assert.Equal(1, calls);
        using var foreign = new HttpClient(new Handler(_ =>
        {
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.Location = new Uri("https://unrelated.example/operation");
            return Task.FromResult(accepted);
        }))
        { BaseAddress = fabric.BaseAddress };
        await Assert.ThrowsAsync<InvalidDataException>(() => new FabricClient(foreign, powerBi, new Tokens())
            .GetDefinitionAsync(Fixtures.Request().WorkspaceId, new(Fixtures.ReportId, "Report", "Report"), default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Foundry_requires_complete_structured_translations(bool incomplete)
    {
        var text = TranslationUnit.Create("Revenue", "Report text");
        var request = Fixtures.Request();
        using var http = new HttpClient(new Handler(async message =>
        {
            Assert.Equal("https://fixture.openai.azure.com/openai/v1/chat/completions", message.RequestUri!.AbsoluteUri);
            using var payload = JsonDocument.Parse(await message.Content!.ReadAsStringAsync());
            Assert.True(payload.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("strict").GetBoolean());
            var entries = request.TargetCultures.Select(c => new TranslationValue(text.Id, c, "Translated")).ToList();
            if (incomplete) entries.RemoveAt(0);
            return Reply(new { choices = new[] { new { finish_reason = "stop", message = new { content = JsonSerializer.Serialize(new { translations = entries }, Core.Json.Options) } } } });
        }));
        var translator = new FoundryTranslator(http, new Tokens(),
            new() { Endpoint = "https://fixture.openai.azure.com/openai/v1/", Deployment = "translation" });
        if (incomplete)
            await Assert.ThrowsAsync<InvalidDataException>(() => translator.TranslateAsync([text], request, default));
        else Assert.Equal(4, (await translator.TranslateAsync([text], request, default)).Count);
    }

    [Fact]
    public async Task Fabric_retries_only_explicit_throttling_and_honors_RetryAfter()
    {
        var count = 0;
        var waits = new List<TimeSpan>();
        using var http = new HttpClient(new Handler(_ =>
        {
            if (++count == 1)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return Task.FromResult(throttled);
            }
            return Task.FromResult(Reply(new { definition = Fixtures.Report() }));
        }))
        { BaseAddress = new Uri("https://api.fabric.microsoft.com/v1/") };
        using var pbi = new HttpClient { BaseAddress = new Uri("https://api.powerbi.com/v1.0/myorg/") };
        var client = new FabricClient(http, pbi, new Tokens(), (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        await client.GetDefinitionAsync(Fixtures.Request().WorkspaceId, new(Fixtures.ReportId, "Report", "Report"), default);
        Assert.Equal(2, count);
        Assert.Equal(TimeSpan.FromSeconds(7), Assert.Single(waits));
    }

    [Fact]
    public async Task Foundry_rejects_lost_placeholders()
    {
        var text = TranslationUnit.Create("Revenue for {name}", "Report text");
        var request = Fixtures.Request();
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Reply(new
        {
            choices = new[]
            {
                new { finish_reason = "stop", message = new { content = JsonSerializer.Serialize(new
                {
                    translations = request.TargetCultures.Select(c => new TranslationValue(text.Id, c, "Lost placeholder"))
                }, Core.Json.Options) } }
            }
        }))));
        var translator = new FoundryTranslator(http, new Tokens(),
            new() { Endpoint = "https://fixture.openai.azure.com/openai/v1/", Deployment = "translation" });
        await Assert.ThrowsAsync<InvalidDataException>(() => translator.TranslateAsync([text], request, default));
    }

    [Fact]
    public async Task Translation_memory_avoids_repeat_LLM_calls_and_invalidates_changed_source()
    {
        var root = Path.Combine(Path.GetTempPath(), "powerbi-localizer-cache-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var inner = new StubTranslator();
            var cached = new CachedTranslator(inner, root, "deployment-v1");
            var request = Fixtures.Request();
            var text = TranslationUnit.Create("Revenue", "Report text");
            await cached.TranslateAsync([text], request, default);
            await cached.TranslateAsync([text], request, default);
            Assert.Equal(1, inner.Calls);
            await cached.TranslateAsync([TranslationUnit.Create("Net revenue", "Report text")], request, default);
            Assert.Equal(2, inner.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    internal sealed class Tokens : IAccessTokens
    {
        public List<string> Scopes { get; } = [];
        public Task<string> GetAsync(string scope, CancellationToken cancellationToken)
        {
            Scopes.Add(scope);
            return Task.FromResult("test-token");
        }
    }
    internal sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
