using System.ComponentModel;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool(Name = ApiRawAccess.SearchTool, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Search HaloPSA's REST API operations (from the instance's OpenAPI spec) for anything the typed tools don't cover. " +
                 "Ranks by path, area and alias, summary and parameter names; returns about 10 hits with op id, risk tier, a one-line summary " +
                 "and whether this server's policy allows it. Next: halopsa_api_describe, then halopsa_api_get (reads) or halopsa_api_invoke (writes).")]
    public static string HalopsaApiSearch(
        ApiRawAccess api,
        [Description("What to find, e.g. \"invoice void\", \"ticket attachments\", \"contract\"")] string query,
        [Description("Optional area (resource) name or alias, e.g. Tickets, Client, customer")] string? area = null,
        [Description("Optional method filter: GET, POST or DELETE")] string? method = null,
        [Description("Optional highest risk tier to include: read, read-sensitive, write, side-effect, admin, destructive, blocked")] string? tier = null) =>
        api.Search(query, area, method, tier);

    [McpServerTool(Name = ApiRawAccess.DescribeTool, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Describe one HaloPSA REST operation: path and query parameters, paging style, response wrapper key, and the request body's fields. " +
                 "Large schemas show common fields first plus a count; pass fields to filter by substring.")]
    public static string HalopsaApiDescribe(
        ApiRawAccess api,
        [Description("Operation id from halopsa_api_search, e.g. \"POST /Tickets\" or \"GET /Invoice/{id}\"; a concrete path such as \"GET /api/Invoice/12\" works too")] string op,
        [Description("Optional substring to filter parameters and body fields, e.g. \"email\"")] string? fields = null) =>
        api.Describe(op, fields);

    [McpServerTool(Name = ApiRawAccess.GetTool, ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("GET any HaloPSA REST endpoint in the API catalog, under this server's policy. Secret-like fields (passwords, tokens, keys) are redacted. " +
                 "Reads are cached like the typed tools; sensitive reads never are. For endpoints with pageinate paging, pass page and page_size " +
                 "instead of building paging parameters. Large responses are trimmed with a note.")]
    public static async Task<string> HalopsaApiGet(
        ApiRawAccess api,
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Path starting with /api/, e.g. /api/Invoice/12 or /api/Invoice?client_id=3")] string endpoint,
        [Description("Optional query parameters as a JSON object, e.g. {\"client_id\":3,\"search\":\"acme\"}, or a query string")] JsonElement? query = null,
        [Description("Optional page number (from 1) for endpoints with pageinate paging")] int? page = null,
        [Description("Optional page size, at most 100 (default 50 when page is given)")] int? page_size = null,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        return await api.GetAsync(client, endpoint, query, page, page_size, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = ApiRawAccess.InvokeTool, Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = true)]
    [Description("POST or DELETE to a HaloPSA REST endpoint in the API catalog, under this server's write policy. The body is checked against the " +
                 "catalog: a single object is wrapped in an array where the endpoint expects one, unknown properties are refused with suggestions " +
                 "(HaloPSA silently drops them), types are checked, and SQL in *sql* properties must pass the halopsa_query guard. " +
                 "Plain writes run at once. Writes that send email/SMS/surveys, admin changes and deletes need the user's confirmation: the " +
                 "client asks them when it can; otherwise the first call returns a dry run with a confirmation_token and changes nothing; show " +
                 "it to the user, then repeat the identical call with confirm=true and the token. Pass confirm=false for a dry run of any write. " +
                 "HaloPSA updates are POSTs with the record's id.")]
    public static async Task<string> HalopsaApiInvoke(
        ApiRawAccess api,
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Path starting with /api/, e.g. /api/Actions or /api/Tickets/123")] string endpoint,
        [Description("POST or DELETE")] string method,
        [Description("JSON body (object or array) for POST; omit for DELETE")] JsonElement? body = null,
        [Description("true to execute with confirmation_token; false for a dry run only")] bool? confirm = null,
        [Description("Token from a previous dry run of this exact request")] string? confirmation_token = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        if (confirm != false) {
            await ApprovalCommandGuard.EnsureAllowedAsync(
                ApprovalCommandGuard.IsActionsWrite(endpoint, method) && ApprovalCommandGuard.HasCommand(body), server, cancellationToken).ConfigureAwait(false);
        }
        var dryRunOnly = confirm == false ? false : (bool?)null;
        if (!McpInteractions.CanAsk(server)) {
            if (!api.Policy.Options.RequireHumanConfirmation) {
                return await api.InvokeAsync(client, endpoint, method, body, confirm, confirmation_token, cancellationToken).ConfigureAwait(false);
            }
            var refused = await api.InvokeAsync(client, endpoint, method, body, dryRunOnly, null, cancellationToken).ConfigureAwait(false);
            return McpInteractions.WithoutConfirmationToken(refused, NoHumanConfirmation);
        }

        var result = await api.InvokeAsync(client, endpoint, method, body, dryRunOnly, null, cancellationToken).ConfigureAwait(false);
        if (confirm == false || !McpInteractions.TryExtractPendingConfirmation(result, out var pendingToken, out var summary)) {
            return McpInteractions.WithoutConfirmationToken(result, "Nothing was changed. Call again without confirm=false to ask the user.");
        }
        var outcome = await McpInteractions.TryConfirmAsync(server, summary, cancellationToken).ConfigureAwait(false);
        return outcome switch {
            ElicitationOutcome.Confirmed => await api.InvokeAsync(
                client, endpoint, method, body, confirm: true, confirmationToken: pendingToken, cancellationToken).ConfigureAwait(false),
            ElicitationOutcome.Declined => McpInteractions.WithoutConfirmationToken(result, "The user declined. Nothing was changed."),
            _ => McpInteractions.WithoutConfirmationToken(result,
                "Nothing was changed. The confirmation prompt couldn't be shown to the user; try again, or make the change in HaloPSA.")
        };
    }

    internal const string NoHumanConfirmation =
        "Nothing was changed. This server requires a person to confirm this write, and this MCP client can't ask them " +
        "(no elicitation support). Make the change in HaloPSA, or use a client that supports confirmation prompts.";
}
