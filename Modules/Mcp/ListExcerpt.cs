using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>Long free-text fields in list rows, cut to an excerpt; <see cref="FullTextTool"/> returns the whole text.</summary>
internal sealed partial record ListExcerpt(string[] Fields, string FullTextTool) {
    internal const int MaxChars = 240;
    internal const string Marker = "…";

    internal static readonly ListExcerpt TicketDetails = new(["details"], "halopsa_get_ticket");
    internal static readonly ListExcerpt OpportunityDetails = new(["details"], "halopsa_get_ticket (opportunities are tickets)");
    internal static readonly ListExcerpt KbArticleBodies = new(["description", "resolution", "notes"], "halopsa_get_kb_article");
    internal static readonly ListExcerpt ReportSql = new(["sql"], "halopsa_get_report_definition");

    [GeneratedRegex(@"<script\b[^>]*>.*?</script\s*>|<style\b[^>]*>.*?</style\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HiddenHtml();

    [GeneratedRegex(@"<[a-zA-Z/!][^>]*>", RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();

    internal IReadOnlyList<string> Apply(JsonArray rows) {
        var targets = rows.OfType<JsonObject>()
            .SelectMany(row => Fields
                .Where(f => row[f] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                .Select(f => (Row: row, Field: f)))
            .ToList();
        var cut = new List<string>();
        foreach (var (row, field) in targets) {
            var (text, wasCut) = Excerpt(row[field]!.GetValue<string>());
            row[field] = text;
            if (wasCut && !cut.Contains(field)) {
                cut.Add(field);
            }
        }
        return cut;
    }

    internal static (string Text, bool Cut) Excerpt(string value) {
        var text = LooksLikeHtml(value) ? PlainText(value) : value;
        text = Whitespace().Replace(text, " ").Trim();
        if (text.Length <= MaxChars) {
            return (text, false);
        }
        var end = MaxChars - Marker.Length;
        if (char.IsHighSurrogate(text[end - 1])) {
            end--;
        }
        return (text[..end].TrimEnd() + Marker, true);
    }

    private static bool LooksLikeHtml(string value) => value.Contains('<', StringComparison.Ordinal) && Tag().IsMatch(value);

    internal static string StripTags(string html) => Tag().Replace(HiddenHtml().Replace(html, " "), " ");

    private static string PlainText(string html) {
        var text = StripTags(html);
        return WebUtility.HtmlDecode(text);
    }
}
