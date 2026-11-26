using System.Text.RegularExpressions;

namespace PowerBiLocalizer.Core;

public sealed record TextExpression(string Fallback, Dictionary<string, string> Translations)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Literal = new("\\G\\s*\"((?:[^\"]|\"\")*)\"\\s*",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex Switch = new(
        @"^\s*SWITCH\s*\(\s*USERCULTURE\s*\(\s*\)\s*,([\s\S]*)\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    public static TextExpression? Parse(string expression)
    {
        var match = Switch.Match(expression);
        var arguments = match.Success ? match.Groups[1].Value : expression;
        var values = new List<string>();
        var offset = 0;
        while (offset < arguments.Length)
        {
            var literal = Literal.Match(arguments, offset);
            if (!literal.Success) return null;
            values.Add(literal.Groups[1].Value.Replace("\"\"", "\"", StringComparison.Ordinal));
            offset = literal.Index + literal.Length;
            if (offset == arguments.Length) break;
            if (arguments[offset++] != ',' || offset == arguments.Length) return null;
        }
        if (values.Count == 0 || (!match.Success && values.Count != 1) || values.Count % 2 != 1)
            return null;
        var translations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < values.Count - 1; i += 2)
            if (!translations.TryAdd(values[i], values[i + 1])) return null;
        return new(values[^1], translations);
    }

    public static string Quote(string text) => "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public string ToDax() => "SWITCH(\n    USERCULTURE(),\n" +
        string.Concat(Translations.Select(p => $"    {Quote(p.Key)}, {Quote(p.Value)},\n")) +
        $"    {Quote(Fallback)}\n)";

    public string Evaluate(string culture) => Translations.GetValueOrDefault(culture, Fallback);
}

public sealed class TranslationCatalog
{
    private readonly Dictionary<string, TranslationUnit> units = [];
    private readonly Dictionary<(string Id, string Culture), string> values = [];
    private readonly HashSet<(string Id, string Culture)> required = [];

    public IReadOnlyList<TranslationUnit> Units => units.Values.Where(u => required.Any(r => r.Id == u.Id)).ToList();
    public bool HasWork => required.Count > 0;

    public TranslationUnit Add(string source, string context, IEnumerable<string> cultures)
    {
        var unit = TranslationUnit.Create(source, context);
        units.TryAdd(unit.Id, unit);
        foreach (var culture in cultures) required.Add((unit.Id, culture));
        return unit;
    }

    public void Accept(IReadOnlyList<TranslationValue> translations, LocalizationRequest request)
    {
        foreach (var value in translations)
        {
            if (!units.ContainsKey(value.Id) || !request.TargetCultures.Contains(value.Culture, StringComparer.Ordinal) ||
                string.IsNullOrWhiteSpace(value.Text) ||
                !values.TryAdd((value.Id, value.Culture), value.Text))
                throw new InvalidDataException("Translation response contains an unknown, empty or duplicate entry.");
        }
        var missing = required.Except(values.Keys).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"Translation response is incomplete ({missing.Count} missing entries).");
    }

    public string Get(TranslationUnit unit, string culture) =>
        values.TryGetValue((unit.Id, culture), out var value) ? value :
            throw new InvalidDataException($"Missing translation for {unit.Id}/{culture}.");
}
