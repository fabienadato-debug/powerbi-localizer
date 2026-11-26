using System.Text.RegularExpressions;

namespace PowerBiLocalizer.Core;

public sealed record AutomaticTextField(string Table, string Property, bool IsMeasure, string SourceLabel);

public sealed record AutomaticReportText(string Template, AutomaticTextField[] Fields)
{
    public string Source => Render(Template, item => item.SourceLabel);

    public string Render(string template, Func<AutomaticTextField, string> caption)
    {
        var matches = Regex.Matches(template, @"\{field(\d+)\}", RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        if (matches.Count != Fields.Length ||
            !matches.Select(m => m.Value).Order(StringComparer.Ordinal).SequenceEqual(
                Enumerable.Range(0, Fields.Length).Select(i => "{field" + i + "}").Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Automatic report text changed its field placeholders.");
        return Regex.Replace(template, @"\{field(\d+)\}", match =>
            caption(Fields[int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]),
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
