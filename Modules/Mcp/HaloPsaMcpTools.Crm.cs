using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private static readonly Dictionary<string, string> IncludeDetails = new() { ["includedetails"] = "true" };

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a HaloPSA client (customer) with its first site, and optionally a main contact. Sends no welcome email. " +
                 "Search halopsa_list_clients first so you don't create a duplicate.")]
    public static Task<string> HalopsaCreateClient(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client name")] string name,
        [Description("Name of the first site (default Main)")] string site_name = "Main",
        [Description("Phone number of the first site")] string? phone = null,
        [Description("Website")] string? website = null,
        [Description("Email domain, used to match incoming email to the client")] string? domain = null,
        [Description("Main contact's full name")] string? contact_name = null,
        [Description("Main contact's email address")] string? contact_email = null,
        [Description("Main contact's phone number")] string? contact_phone = null,
        [Description("Top level (parent group) ID")] int? toplevel_id = null,
        [Description("Account manager's agent ID")] int? account_manager_id = null,
        [Description("Notes")] string? notes = null,
        CancellationToken cancellationToken = default) {
        var body = new Dictionary<string, object> {
            ["name"] = Blank(name) ?? throw new ToolInputException("name is required"),
            ["newclient_sitename"] = Blank(site_name) ?? throw new ToolInputException("site_name is required"),
            ["newclient_sendwelcomeemail"] = false
        };
        if (Blank(contact_name) is null && (Blank(contact_email) ?? Blank(contact_phone)) is not null) {
            throw new ToolInputException("contact_name is required with contact_email or contact_phone");
        }
        SetIfText(body, "newclient_phonenumber", phone);
        SetIfText(body, "newclient_domain", domain);
        SetIfText(body, "newclient_contactname", contact_name);
        SetIfText(body, "newclient_contactemail", contact_email);
        SetIfText(body, "newclient_contactphonenumber", contact_phone);
        SetIfText(body, "website", website);
        SetIfText(body, "notes", notes);
        SetIfPositive(body, "toplevel_id", toplevel_id);
        SetIfPositive(body, "accountmanagertech", account_manager_id);
        return SaveAsync(clientFactory, httpContextAccessor, appConfig, "client", "/api/Client", body,
            [HaloPsaCacheTags.Clients, HaloPsaCacheTags.Sites, HaloPsaCacheTags.Users], cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update an existing HaloPSA client by ID; only fields you pass are sent. Phone numbers and addresses belong to the client's sites: use halopsa_update_site.")]
    public static Task<string> HalopsaUpdateClient(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client ID")] int id,
        [Description("New name")] string? name = null,
        [Description("New website")] string? website = null,
        [Description("New top level (parent group) ID")] int? toplevel_id = null,
        [Description("New account manager's agent ID")] int? account_manager_id = null,
        [Description("ID of the site to make the main site")] int? main_site_id = null,
        [Description("New notes")] string? notes = null,
        [Description("Set inactive (true/false)")] bool? inactive = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "name", name);
        SetIfText(body, "website", website);
        SetIfText(body, "notes", notes);
        SetIfPositive(body, "toplevel_id", toplevel_id);
        SetIfPositive(body, "accountmanagertech", account_manager_id);
        SetIfPositive(body, "main_site_id", main_site_id);
        SetIfBool(body, "inactive", inactive);
        RequireChange(body);
        return SaveAsync(clientFactory, httpContextAccessor, appConfig, "client", "/api/Client", body,
            [HaloPsaCacheTags.Clients, HaloPsaCacheTags.Client(id)], cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a single HaloPSA site by ID, with its addresses and contact details.")]
    public static Task<string> HalopsaGetSite(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Site ID (halopsa_list_sites)")] int id,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, HaloPsaCacheTags.SiteArea, id, null, cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a site for a HaloPSA client.")]
    public static Task<string> HalopsaCreateSite(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client ID")] int client_id,
        [Description("Site name")] string name,
        [Description("Phone number")] string? phone = null,
        [Description("Address line 1")] string? address_line1 = null,
        [Description("Address line 2")] string? address_line2 = null,
        [Description("City (address line 3)")] string? city = null,
        [Description("State, county or region (address line 4)")] string? region = null,
        [Description("Postcode or ZIP")] string? postcode = null,
        [Description("SLA ID (halopsa_list_slas)")] int? sla_id = null,
        [Description("Notes")] string? notes = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(client_id, "client_id");
        var body = new Dictionary<string, object> {
            ["client_id"] = client_id,
            ["name"] = Blank(name) ?? throw new ToolInputException("name is required")
        };
        SetIfText(body, "phonenumber", phone);
        SetIfText(body, "notes", notes);
        SetIfPositive(body, "sla_id", sla_id);
        if (AddressLines(address_line1, address_line2, city, region, postcode) is { Count: > 0 } address) {
            body["delivery_address"] = address;
        }
        return SaveAsync(clientFactory, httpContextAccessor, appConfig, "site", "/api/Site", body,
            [HaloPsaCacheTags.Sites, HaloPsaCacheTags.Client(client_id)], cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update an existing HaloPSA site by ID; only fields you pass change. Address lines you leave out keep their current text.")]
    public static Task<string> HalopsaUpdateSite(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Site ID")] int id,
        [Description("New name")] string? name = null,
        [Description("New phone number")] string? phone = null,
        [Description("New address line 1")] string? address_line1 = null,
        [Description("New address line 2")] string? address_line2 = null,
        [Description("New city (address line 3)")] string? city = null,
        [Description("New state, county or region (address line 4)")] string? region = null,
        [Description("New postcode or ZIP")] string? postcode = null,
        [Description("New SLA ID (halopsa_list_slas)")] int? sla_id = null,
        [Description("New notes")] string? notes = null,
        [Description("Set inactive (true/false)")] bool? inactive = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "name", name);
        SetIfText(body, "phonenumber", phone);
        SetIfText(body, "notes", notes);
        SetIfPositive(body, "sla_id", sla_id);
        SetIfBool(body, "inactive", inactive);
        var address = AddressLines(address_line1, address_line2, city, region, postcode);
        if (address.Count > 0) {
            body["delivery_address"] = address;
        }
        RequireChange(body);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            if (address.Count > 0) {
                var site = await client.GetAsync<JsonElement>($"/api/Site/{id}", IncludeDetails, cancellationToken).ConfigureAwait(false);
                if (site.TryGetProperty("delivery_address", out var current)
                    && JsonSerializer.SerializeToNode(current) is JsonObject merged) {
                    foreach (var (line, text) in address) {
                        merged[line] = JsonSerializer.SerializeToNode(text);
                    }
                    body["delivery_address"] = merged;
                }
            }
            return await SaveAsync(client, "site", "/api/Site", body,
                [HaloPsaCacheTags.Sites, HaloPsaCacheTags.Entity(HaloPsaCacheTags.SiteArea, id)], cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a single client contract by ID with its details, and optionally its billing periods. For hours used against hours included, use halopsa_get_contract_utilisation.")]
    public static Task<string> HalopsaGetContract(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Contract ID (halopsa_list_contracts)")] int id,
        [Description("Include the contract's periods")] bool include_periods = false,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, "ClientContract", id,
            include_periods ? new() { ["includeperiods"] = "true" } : null, cancellationToken);

    private static Dictionary<string, object> AddressLines(string? line1, string? line2, string? city, string? region, string? postcode) {
        var address = new Dictionary<string, object>();
        SetIfText(address, "line1", line1);
        SetIfText(address, "line2", line2);
        SetIfText(address, "line3", city);
        SetIfText(address, "line4", region);
        SetIfText(address, "postcode", postcode);
        return address;
    }

    private static void SetIfBool(Dictionary<string, object> target, string key, bool? value) {
        if (value is { } flag) {
            target[key] = flag;
        }
    }

    private static void RequireChange(Dictionary<string, object> body) {
        if (body.Count <= 1) {
            throw new ToolInputException("provide at least one field to update");
        }
    }

    private static Task<string> SaveAsync(
        HaloPsaClientFactory clientFactory, IHttpContextAccessor? httpContextAccessor, AppConfig appConfig,
        string key, string endpoint, Dictionary<string, object> body, string[] tags, CancellationToken cancellationToken) =>
        WithClient(clientFactory, httpContextAccessor, appConfig,
            client => SaveAsync(client, key, endpoint, body, tags, cancellationToken), cancellationToken);

    private static async Task<string> SaveAsync(
        HaloPsaClient client, string key, string endpoint, Dictionary<string, object> body, string[] tags, CancellationToken cancellationToken) {
        var saved = await client.PostAsync<JsonElement>(endpoint, new[] { body }, cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);
        return await RenderVerifiedAsync(client, key, endpoint, body, saved, cancellationToken).ConfigureAwait(false);
    }

    private static Task<string> GetRecordAsync(
        HaloPsaClientFactory clientFactory, IHttpContextAccessor? httpContextAccessor, AppConfig appConfig,
        string area, int id, Dictionary<string, string>? query, CancellationToken cancellationToken, bool allowNegativeId = false) {
        if (!allowNegativeId || id == 0) {
            RequirePositive(id, "id");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/{area}/{id}",
                new Dictionary<string, string>(query ?? []) { ["includedetails"] = "true" },
                [HaloPsaCacheTags.Entity(area, id)], cancellationToken).ConfigureAwait(false);
            return RenderData(HaloPsaJson.First(data) ?? data);
        }, cancellationToken);
    }
}
