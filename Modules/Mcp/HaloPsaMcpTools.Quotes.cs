using System.ComponentModel;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const string QuoteLinesError =
        "lines must be a JSON array of 1-200 {name, quantity, price, cost?, item_id?, description?, note?} objects; " +
        "name is text, quantity is above 0, price and cost are 0 or more";

    private const int MaxQuoteLines = 200;

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a quote for a client with its lines. It isn't sent to the customer. Take item_id, name, price and cost from halopsa_list_items for catalogue " +
                 "items; other lines need no item_id. Check read_back in the result: it lists any line value HaloPSA didn't keep.")]
    public static Task<string> HalopsaCreateQuote(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client ID")] int client_id,
        [Description("Quote title")] string title,
        [Description("Lines as a JSON array of {name, quantity, price, cost?, item_id?, description?, note?}; price and cost are per unit, before tax")] JsonElement lines,
        [Description("Site ID")] int? site_id = null,
        [Description("End user (contact) ID; HaloPSA can refuse a quote without one")] int? user_id = null,
        [Description("Ticket or opportunity ID to link the quote to")] int? ticket_id = null,
        [Description("Expiry date (ISO 8601 UTC)")] string? expiry_date = null,
        [Description("Note shown on the quote")] string? note = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(client_id, "client_id");
        var body = new Dictionary<string, object> {
            ["client_id"] = client_id,
            ["title"] = Blank(title) ?? throw new ToolInputException("title is required"),
            ["lines"] = QuoteLines(lines)
        };
        SetIfPositive(body, "site_id", site_id);
        SetIfPositive(body, "user_id", user_id);
        SetIfPositive(body, "ticket_id", ticket_id);
        SetIfText(body, "note", note);
        SetExpiry(body, expiry_date);
        return SaveAsync(clientFactory, httpContextAccessor, appConfig, "quote", "/api/Quotation", body,
            [HaloPsaCacheTags.Collection("Quotation")], cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update a quote's title, contact, linked ticket, expiry date, customer reference or note by ID; only fields you pass are sent. " +
                 "It doesn't change lines or status, or send the quote: do those in HaloPSA.")]
    public static Task<string> HalopsaUpdateQuote(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Quote ID")] int id,
        [Description("New title")] string? title = null,
        [Description("New end user (contact) ID")] int? user_id = null,
        [Description("New linked ticket or opportunity ID")] int? ticket_id = null,
        [Description("New expiry date (ISO 8601 UTC)")] string? expiry_date = null,
        [Description("New customer purchase order reference")] string? po_ref = null,
        [Description("New note shown on the quote")] string? note = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "title", title);
        SetIfPositive(body, "user_id", user_id);
        SetIfPositive(body, "ticket_id", ticket_id);
        SetIfText(body, "po_ref", po_ref);
        SetIfText(body, "note", note);
        SetExpiry(body, expiry_date);
        RequireChange(body);
        return SaveAsync(clientFactory, httpContextAccessor, appConfig, "quote", "/api/Quotation", body,
            [HaloPsaCacheTags.Collection("Quotation"), HaloPsaCacheTags.Entity("Quotation", id)], cancellationToken);
    }

    private static void SetExpiry(Dictionary<string, object> body, string? expiryDate) {
        if (Blank(expiryDate) is not { } text) {
            return;
        }
        if (!TryParseUtc(text, default, out var expiry)) {
            throw new ToolInputException("expiry_date must be an ISO 8601 date");
        }
        body["expiry_date"] = expiry;
    }

    private static List<Dictionary<string, object>> QuoteLines(JsonElement value) {
        if (value.ValueKind == JsonValueKind.String) {
            try {
                value = JsonElement.Parse(value.GetString()!);
            } catch (JsonException) {
                throw new ToolInputException(QuoteLinesError);
            }
        }
        return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is > 0 and <= MaxQuoteLines
            ? [.. value.EnumerateArray().Select(QuoteLine)]
            : throw new ToolInputException(QuoteLinesError);
    }

    private static Dictionary<string, object> QuoteLine(JsonElement line) {
        if (line.ValueKind != JsonValueKind.Object) {
            throw new ToolInputException(QuoteLinesError);
        }
        string[] known = ["name", "quantity", "price", "cost", "item_id", "description", "note"];
        if (line.EnumerateObject().Select(p => p.Name).FirstOrDefault(n => !known.Contains(n)) is { } unknown) {
            throw new ToolInputException($"unknown line field '{unknown}'; {QuoteLinesError}");
        }
        var price = LineNumber(line, "price") ?? throw new ToolInputException(QuoteLinesError);
        var quantity = LineNumber(line, "quantity");
        var body = new Dictionary<string, object> {
            ["name"] = Blank(HaloPsaJson.String(line, "name")) ?? throw new ToolInputException(QuoteLinesError),
            ["quantity"] = quantity is > 0 ? quantity : throw new ToolInputException(QuoteLinesError),
            ["price"] = price,
            ["baseprice"] = price
        };
        if (LineNumber(line, "cost") is { } cost) {
            body["costprice"] = cost;
        }
        SetIfPositive(body, "item_id", HaloPsaJson.Int(line, "item_id"));
        SetIfText(body, "long_description", HaloPsaJson.String(line, "description"));
        SetIfText(body, "note", HaloPsaJson.String(line, "note"));
        return body;
    }

    private static decimal? LineNumber(JsonElement line, string name) {
        if (!line.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) {
            return null;
        }
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number >= 0
            ? number
            : throw new ToolInputException(QuoteLinesError);
    }
}
