using System.Net;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

/// <summary>Turns note text into the HTML HaloPSA renders for <c>note_html</c>.</summary>
internal static partial class NoteHtml {
    [GeneratedRegex(@"</?(p|br|div|span|b|i|u|s|strong|em|ul|ol|li|a|h[1-6]|table|thead|tbody|tr|td|th|pre|code|blockquote|hr|img|font)(\s[^<>]*)?/?>|&(#\d+|#x[0-9a-fA-F]+|[a-zA-Z]+);",
        RegexOptions.IgnoreCase)]
    private static partial Regex Markup();

    internal static string? From(string? note) =>
        string.IsNullOrEmpty(note) || Markup().IsMatch(note) ? note : Lines(note);

    // HaloPSA rebuilds the plain note by stripping tags, so the newline after <br> keeps its line breaks.
    internal static string Lines(string text) =>
        string.Join("<br>\n", text.Split('\n').Select(l => WebUtility.HtmlEncode(l.TrimEnd('\r'))));
}
