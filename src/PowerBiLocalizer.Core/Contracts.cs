using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PowerBiLocalizer.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

public sealed record LocalizationRequest
{
    public Guid WorkspaceId { get; init; }
    public string SourceCulture { get; init; } = "en-US";
    public string[] TargetCultures { get; init; } = ["fr-FR", "es-ES", "it-IT", "pl-PL"];
    public Dictionary<string, string> Glossary { get; init; } = [];

    public void Validate()
    {
        if (WorkspaceId == Guid.Empty)
            throw new ArgumentException("workspaceId must be a non-empty UUID.");
        if (SourceCulture != "en-US")
            throw new ArgumentException("This version requires en-US as source and fallback culture.");
        if (TargetCultures is null || TargetCultures.Length is < 1 or > 20 ||
            TargetCultures.Distinct(StringComparer.OrdinalIgnoreCase).Count() != TargetCultures.Length)
            throw new ArgumentException("Supply 1 to 20 distinct target cultures.");
        foreach (var culture in TargetCultures)
        {
            var parsed = CultureInfo.GetCultureInfo(culture);
            if (parsed.IsNeutralCulture || parsed.Name != culture || culture == SourceCulture)
                throw new ArgumentException($"Invalid target culture: {culture}.");
        }
        if (Glossary is null || Glossary.Count > 500 || Glossary.Any(p => p.Key.Length > 500 || p.Value is null || p.Value.Length > 2000))
            throw new ArgumentException("Glossary exceeds supported limits.");
    }
}

public sealed record FabricItem(Guid Id, string DisplayName, string Type);
public sealed record DefinitionPart(string Path, string Payload, string PayloadType = "InlineBase64")
{
    public byte[] Bytes()
    {
        if (PayloadType != "InlineBase64")
            throw new InvalidDataException($"Unsupported payload type: {PayloadType}.");
        return Convert.FromBase64String(Payload);
    }

    public string Text() => new UTF8Encoding(false, true).GetString(Bytes()).TrimStart('\uFEFF');
    public static DefinitionPart FromText(string path, string content) =>
        new(path, Convert.ToBase64String(Encoding.UTF8.GetBytes(content)));
}

public sealed record ItemDefinition(string Format, List<DefinitionPart> Parts)
{
    public void Validate()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in Parts)
        {
            var segments = part.Path.Split('/');
            if (string.IsNullOrWhiteSpace(part.Path) || part.Path.Contains('\\') ||
                segments.Any(s => s is "" or "." or ".." || s.Contains(':')) ||
                !paths.Add(part.Path))
                throw new InvalidDataException($"Invalid or duplicate definition path: {part.Path}.");
            _ = part.Bytes();
        }
        if (Parts.Count == 0)
            throw new InvalidDataException("Definition has no parts.");
    }

    public string Fingerprint() => Json.Hash(string.Join("\n", Parts
        .Where(p => p.Path != ".platform")
        .OrderBy(p => p.Path, StringComparer.Ordinal)
        .Select(p => p.Path + ":" + Convert.ToHexString(SHA256.HashData(p.Bytes())))));

    public DefinitionPart Required(string path) => Parts.SingleOrDefault(p => p.Path == path)
        ?? throw new InvalidDataException($"Missing definition part: {path}.");
}

public sealed record Diagnostic(string Code, string Message, bool Blocking = true);
public sealed record TranslationUnit(string Id, string Source, string Context)
{
    public static TranslationUnit Create(string source, string context) =>
        new(Json.Hash(context + "\n" + source), source, context);
}

public sealed record TranslationValue(string Id, string Culture, string Text);
public interface ITranslator
{
    Task<IReadOnlyList<TranslationValue>> TranslateAsync(
        IReadOnlyList<TranslationUnit> texts, LocalizationRequest request, CancellationToken cancellationToken);
}

public interface IFabricClient
{
    Task<IReadOnlyList<FabricItem>> ListItemsAsync(Guid workspaceId, CancellationToken cancellationToken);
    Task<ItemDefinition> GetDefinitionAsync(Guid workspaceId, FabricItem item, CancellationToken cancellationToken);
    Task UpdateDefinitionAsync(Guid workspaceId, FabricItem item, ItemDefinition definition, CancellationToken cancellationToken);
    Task RefreshTextTableAsync(Guid workspaceId, Guid modelId, CancellationToken cancellationToken);
}

public enum JobStatus
{
    Queued, Analyzing, PreviewReady, Blocked, Applying, Applied,
    Failed, NeedsAttention, Restoring, Restored
}

public sealed record ItemPlan(FabricItem Item, ItemDefinition Original, ItemDefinition Candidate,
    bool RequiresRefresh = false, int MetadataTranslations = 0, int TextMeasures = 0,
    int ReportBindings = 0, int MovedMeasures = 0)
{
    public bool Changed => Original.Fingerprint() != Candidate.Fingerprint();
    public string DeploymentState { get; set; } = "NotStarted";
    public string? AppliedFingerprint { get; set; }
}

public sealed class Job
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required LocalizationRequest Request { get; init; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ItemPlan> Items { get; set; } = [];
    public List<Diagnostic> Diagnostics { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class ConflictException(string message) : Exception(message);
