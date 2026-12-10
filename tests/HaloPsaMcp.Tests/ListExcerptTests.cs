using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ListExcerptTests {
    private static PagedListResult Page(params string[] rows) =>
        new([.. rows.Select(r => JsonElement.Parse(r))], false, 0);

    private static string Row(string field, string text) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["id"] = 1, ["summary"] = "Printer down", [field] = text });

    [Fact]
    public void Long_text_is_cut_to_the_limit_with_a_marker() {
        var (text, cut) = ListExcerpt.Excerpt(string.Join(" ", Enumerable.Repeat("word", 200)));

        Assert.True(cut);
        Assert.True(text.Length <= ListExcerpt.MaxChars, text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.EndsWith(ListExcerpt.Marker, text, StringComparison.Ordinal);
        Assert.StartsWith("word word", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Short_text_has_its_whitespace_collapsed_and_no_marker() {
        var (text, cut) = ListExcerpt.Excerpt("  Line one\r\n\r\n\tline   two  ");

        Assert.False(cut);
        Assert.Equal("Line one line two", text);
    }

    [Fact]
    public void Html_details_become_plain_text() {
        var (text, cut) = ListExcerpt.Excerpt(
            "<html><head><style>p { color: red; }</style></head><body><p>Hello&nbsp;team,</p><div>The <b>printer</b> &amp; scanner are down.</div></body></html>");

        Assert.False(cut);
        Assert.Equal("Hello team, The printer & scanner are down.", text.Replace(' ', ' '));
    }

    [Fact]
    public void Text_with_a_less_than_sign_is_not_treated_as_html() {
        var (text, _) = ListExcerpt.Excerpt("disk usage < 10% on server");

        Assert.Equal("disk usage < 10% on server", text);
    }

    [Fact]
    public void List_tickets_rows_carry_a_details_excerpt_and_a_note_naming_get_ticket() {
        var longDetails = "<p>" + new string('x', 5000) + "</p>";

        var json = JsonElement.Parse(HaloPsaMcpTools.RenderRows("tickets", Page(Row("details", longDetails), Row("details", "Short")),
            HaloPsaMcpConstants.TicketSummaryFields, excerpt: ListExcerpt.TicketDetails));

        var rows = json.GetProperty("tickets");
        var details = rows[0].GetProperty("details").GetString()!;
        Assert.Equal(ListExcerpt.MaxChars, details.Length);
        Assert.EndsWith(ListExcerpt.Marker, details, StringComparison.Ordinal);
        Assert.Equal("Short", rows[1].GetProperty("details").GetString());
        Assert.Equal("Printer down", rows[0].GetProperty("summary").GetString());
        Assert.Contains("halopsa_get_ticket", json.GetProperty("excerpt_note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void No_note_when_nothing_was_cut() {
        var json = JsonElement.Parse(HaloPsaMcpTools.RenderRows("tickets", Page(Row("details", "Short")),
            HaloPsaMcpConstants.TicketSummaryFields, excerpt: ListExcerpt.TicketDetails));

        Assert.False(json.TryGetProperty("excerpt_note", out _));
    }

    [Fact]
    public void Kb_article_bodies_are_cut_and_only_cut_fields_are_named() {
        var row = JsonSerializer.Serialize(new { id = 3, name = "VPN setup", description = new string('d', 1000), resolution = "Reconnect." });

        var json = JsonElement.Parse(HaloPsaMcpTools.RenderRows("articles", Page(row), null, excerpt: ListExcerpt.KbArticleBodies));

        var note = json.GetProperty("excerpt_note").GetString()!;
        Assert.StartsWith("description cut", note, StringComparison.Ordinal);
        Assert.DoesNotContain("resolution", note, StringComparison.Ordinal);
        Assert.Contains("halopsa_get_kb_article", note, StringComparison.Ordinal);
        Assert.Equal("Reconnect.", json.GetProperty("articles")[0].GetProperty("resolution").GetString());
    }

    [Fact]
    public void Action_notes_stay_whole() {
        var note = new string('n', 2000);

        var json = JsonElement.Parse(HaloPsaMcpTools.RenderRows("actions", Page(Row("note", note)), HaloPsaMcpConstants.ActionSummaryFields));

        Assert.Equal(note, json.GetProperty("actions")[0].GetProperty("note").GetString());
    }
}
