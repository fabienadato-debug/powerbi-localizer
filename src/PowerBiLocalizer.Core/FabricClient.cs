using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;

namespace PowerBiLocalizer.Core;

public interface IAccessTokens
{
    Task<string> GetAsync(string scope, CancellationToken cancellationToken);
}

public sealed class AzureAccessTokens(TokenCredential credential) : IAccessTokens
{
    public async Task<string> GetAsync(string scope, CancellationToken cancellationToken) =>
        (await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken)).Token;
}

public sealed class FabricClient(
    HttpClient fabric, HttpClient powerBi, IAccessTokens tokens,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IFabricClient
{
    public const string FabricScope = "https://api.fabric.microsoft.com/.default";
    public const string PowerBiScope = "https://analysis.windows.net/powerbi/api/.default";
    private readonly Func<TimeSpan, CancellationToken, Task> pause = delay ?? Task.Delay;

    public async Task<IReadOnlyList<FabricItem>> ListItemsAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var result = new List<FabricItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        do
        {
            var url = $"workspaces/{workspaceId}/items" +
                      (token is null ? "" : "?continuationToken=" + Uri.EscapeDataString(token));
            using var response = await SendAsync(fabric, HttpMethod.Get, new Uri(fabric.BaseAddress!, url), null,
                FabricScope, cancellationToken);
            using var body = await ReadAsync(response, cancellationToken);
            foreach (var item in body.RootElement.GetProperty("value").EnumerateArray())
            {
                var type = item.GetProperty("type").GetString()!;
                if (type is not ("Report" or "SemanticModel")) continue;
                var id = item.GetProperty("id").GetGuid();
                if (result.Any(i => i.Id == id))
                    throw new InvalidDataException("Fabric returned a duplicate item UUID.");
                result.Add(new(id, item.GetProperty("displayName").GetString()!, type));
            }
            token = body.RootElement.TryGetProperty("continuationToken", out var next) ? next.GetString() : null;
            if (token is not null && (!seen.Add(token) || seen.Count > 1000))
                throw new InvalidDataException("Fabric pagination did not converge.");
        } while (!string.IsNullOrEmpty(token));
        return result;
    }

    public async Task<ItemDefinition> GetDefinitionAsync(Guid workspaceId, FabricItem item, CancellationToken cancellationToken)
    {
        var format = item.Type == "Report" ? "PBIR" : "TMDL";
        var uri = new Uri(fabric.BaseAddress!, $"workspaces/{workspaceId}/{Collection(item)}/{item.Id}/getDefinition?format={format}");
        using var body = await OperationAsync(uri, null, true, cancellationToken)
                         ?? throw new InvalidDataException("Fabric returned no definition result.");
        var definition = body.RootElement.GetProperty("definition");
        var returnedFormat = definition.TryGetProperty("format", out var f) ? f.GetString() : format;
        if (returnedFormat != format)
            throw new InvalidDataException($"Unsupported definition format: {returnedFormat}.");
        var parts = definition.GetProperty("parts").Deserialize<List<DefinitionPart>>(Json.Options)
                    ?? throw new InvalidDataException("Definition parts are missing.");
        var result = new ItemDefinition(format, parts);
        result.Validate();
        return result;
    }

    public async Task UpdateDefinitionAsync(Guid workspaceId, FabricItem item, ItemDefinition definition,
        CancellationToken cancellationToken)
    {
        definition.Validate();
        var uri = new Uri(fabric.BaseAddress!, $"workspaces/{workspaceId}/{Collection(item)}/{item.Id}/updateDefinition");
        var payload = new
        {
            definition = new
            {
                format = definition.Format,
                parts = definition.Parts.Where(p => p.Path != ".platform").ToList()
            }
        };
        using var result = await OperationAsync(uri, payload, false, cancellationToken);
    }

    private async Task<JsonDocument?> OperationAsync(Uri uri, object? payload, bool resultRequired,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var ct = timeout.Token;
        using var initial = await SendAsync(fabric, HttpMethod.Post, uri, payload, FabricScope, ct);
        if (initial.StatusCode != HttpStatusCode.Accepted)
            return resultRequired ? await ReadAsync(initial, ct) : null;
        var operation = initial.Headers.Location;
        if (initial.Headers.TryGetValues("x-ms-operation-id", out var ids))
        {
            var values = ids.ToArray();
            if (values.Length != 1 || !Guid.TryParse(values[0], out var operationId))
                throw new InvalidDataException("Accepted operation has an invalid operation ID.");
            operation = new Uri(fabric.BaseAddress!, "operations/" + operationId);
        }
        if (operation is null)
            throw new InvalidDataException("Accepted operation has no tracking URL; do not retry the POST blindly.");
        operation = ResolveTrusted(fabric, operation);
        var interval = RetryAfter(initial, TimeSpan.FromSeconds(1));
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            await pause(interval, ct);
            using var response = await SendAsync(fabric, HttpMethod.Get, operation, null, FabricScope, ct);
            using var body = await ReadAsync(response, ct);
            var status = body.RootElement.GetProperty("status").GetString();
            if (status == "Succeeded")
            {
                if (!resultRequired) return null;
                using var result = await SendAsync(fabric, HttpMethod.Get,
                    new Uri(operation.AbsoluteUri.TrimEnd('/') + "/result"), null, FabricScope, ct);
                return await ReadAsync(result, ct);
            }
            if (status is "Failed" or "Cancelled")
                throw new InvalidOperationException($"Fabric operation {operation.Segments.Last()} ended with {status}.");
            if (status is not ("NotStarted" or "Running"))
                throw new InvalidDataException($"Unrecognized Fabric operation status: {status}.");
            interval = RetryAfter(response, TimeSpan.FromSeconds(1));
        }
        throw new TimeoutException("Fabric operation exceeded its polling budget.");
    }

    public async Task RefreshTextTableAsync(Guid workspaceId, Guid modelId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var ct = timeout.Token;
        var uri = new Uri(powerBi.BaseAddress!, $"groups/{workspaceId}/datasets/{modelId}/refreshes");
        using var initial = await SendAsync(powerBi, HttpMethod.Post, uri, new
        {
            type = "full",
            commitMode = "transactional",
            objects = new[] { new { table = ModelDocument.TextTable } }
        }, PowerBiScope, ct);
        if (initial.StatusCode != HttpStatusCode.Accepted || initial.Headers.Location is null)
            throw new InvalidDataException("Targeted refresh did not return an accepted operation and tracking URL.");
        var tracking = initial.Headers.Location.IsAbsoluteUri
            ? initial.Headers.Location : new Uri(powerBi.BaseAddress!, initial.Headers.Location);
        var segments = tracking.AbsolutePath.TrimEnd('/').Split('/');
        if (segments.Length < 2 || segments[^2] != "refreshes" ||
            !Guid.TryParse(segments[^1], out var refreshId))
            throw new InvalidDataException("Targeted refresh returned an invalid refresh identifier.");
        // Location supplies only the identifier, never a trusted destination for bearer tokens.
        var operation = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/" + refreshId);
        var interval = RetryAfter(initial, TimeSpan.FromSeconds(2));
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            await pause(interval, ct);
            using var response = await SendAsync(powerBi, HttpMethod.Get, operation, null, PowerBiScope, ct);
            using var body = await ReadAsync(response, ct);
            var status = body.RootElement.GetProperty("status").GetString();
            if (status == "Completed") return;
            if (status is "Failed" or "Cancelled" or "Disabled")
                throw new InvalidOperationException($"Report Text refresh ended with {status}; inspect Power BI refresh details.");
            if (status is not ("Unknown" or "NotStarted" or "InProgress"))
                throw new InvalidDataException($"Unrecognized refresh status: {status}.");
            interval = RetryAfter(response, TimeSpan.FromSeconds(2));
        }
        throw new TimeoutException("Text table refresh exceeded its polling budget.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, Uri uri,
        object? payload, string scope, CancellationToken cancellationToken)
    {
        _ = ResolveTrusted(client, uri);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var message = new HttpRequestMessage(method, uri);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(scope, cancellationToken));
            if (payload is not null) message.Content = JsonContent.Create(payload, options: Json.Options);
            var response = await client.SendAsync(message, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 4)
            {
                var wait = RetryAfter(response, TimeSpan.FromSeconds(Math.Pow(2, attempt)));
                response.Dispose();
                await pause(wait, cancellationToken);
                continue;
            }
            if (response.IsSuccessStatusCode) return response;
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new HttpRequestException(
                $"Remote API returned HTTP {status} for {method} {uri.AbsolutePath}. " +
                "A failed write may have reached the service; inspect the job before restoring or retrying.",
                null, (HttpStatusCode)status);
        }
        throw new InvalidOperationException("HTTP retry budget exhausted.");
    }

    private static string Collection(FabricItem item) => item.Type switch
    {
        "Report" => "reports",
        "SemanticModel" => "semanticModels",
        _ => throw new ArgumentException("Unsupported Fabric item type.")
    };

    private static Uri ResolveTrusted(HttpClient client, Uri uri)
    {
        var resolved = uri.IsAbsoluteUri ? uri : new Uri(client.BaseAddress!, uri);
        var root = client.BaseAddress!;
        if (resolved.Scheme != root.Scheme || resolved.Authority != root.Authority ||
            !resolved.AbsolutePath.StartsWith(root.AbsolutePath, StringComparison.Ordinal))
            throw new InvalidDataException("The remote API supplied an unexpected tracking URL.");
        return resolved;
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response, TimeSpan fallback) =>
        response.Headers.RetryAfter?.Delta ??
        (response.Headers.RetryAfter?.Date is { } date ? TimeSpan.FromSeconds(Math.Max(0, (date - DateTimeOffset.UtcNow).TotalSeconds)) : fallback);

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
}
