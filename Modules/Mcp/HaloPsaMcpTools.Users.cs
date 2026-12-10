using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    internal static readonly string[] UserDetailFields = [
        "id", "name", "firstname", "surname", "initials", "title", "jobtitle", "emailaddress", "email2", "phonenumber", "mobilenumber",
        "client_id", "client_name", "site_id", "site_name", "department_id", "department_name", "inactive", "isserviceaccount",
        "isimportantcontact", "roles", "role_ids", "role_list", "claims", "notes", "datecreated", "lastupdated"
    ];

    internal static readonly string[] AgentDetailFields = [
        "id", "name", "firstname", "surname", "initials", "email", "jobtitle", "team", "teams", "department", "departments",
        "default_team_id", "role_list", "roles", "claims", "is_admin", "isdisabled", "isapiagent", "licence_type", "linemanager",
        "linemanager_name", "timezone", "workday_id", "workday_name"
    ];

    private sealed record NewUser(
        [property: JsonPropertyName("client_id")] int ClientId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("site_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SiteId,
        [property: JsonPropertyName("firstname"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FirstName,
        [property: JsonPropertyName("surname"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Surname,
        [property: JsonPropertyName("emailaddress"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Email,
        [property: JsonPropertyName("phonenumber"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Phone,
        [property: JsonPropertyName("mobilenumber"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mobile,
        [property: JsonPropertyName("jobtitle"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JobTitle);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get an end user with their roles and contact details. Omit id for whoever is signed in: a compact identity " +
                 "(id, name, email, team, job title; identity says agent or end_user) with the names of the permissions granted to it. " +
                 "include_claims=true adds HaloPSA's raw claims list.")]
    public static Task<string> HalopsaGetUser(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("End user ID; omit for the signed-in agent or user")] int? id = null,
        [Description("Without id: also return the raw claims list (often over 100 entries). Default false.")] bool include_claims = false,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            if (id is not { } userId) {
                return await SignedInIdentityAsync(client, include_claims, cancellationToken).ConfigureAwait(false);
            }
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Users/{userId}",
                new Dictionary<string, string> { ["includedetails"] = "true" }, [HaloPsaCacheTags.User(userId)], cancellationToken).ConfigureAwait(false);
            return RenderData(data, UserDetailFields);
        }, cancellationToken);

    internal static async Task<string> SignedInIdentityAsync(HaloPsaClient client, bool includeClaims, CancellationToken cancellationToken) {
        if (await SignedInAgentAsync(client, cancellationToken).ConfigureAwait(false) is { } agent && HaloPsaJson.Int(agent, "id") is > 0) {
            return RenderIdentity(agent, "agent", includeClaims);
        }
        var user = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Users/me", null, [HaloPsaCacheTags.Users], cancellationToken)
            .ConfigureAwait(false);
        return RenderIdentity(user, "end_user", includeClaims);
    }

    internal static string RenderIdentity(JsonElement record, string identity, bool includeClaims) {
        var agent = identity == "agent";
        var envelope = new JsonObject {
            ["identity"] = identity,
            ["id"] = HaloPsaJson.Int(record, "id"),
            ["name"] = HaloPsaJson.String(record, "name"),
            ["email"] = HaloPsaJson.String(record, agent ? "email" : "emailaddress"),
            ["team"] = agent ? HaloPsaJson.String(record, "team") : null,
            ["client"] = agent ? null : HaloPsaJson.String(record, "client_name"),
            ["job_title"] = HaloPsaJson.String(record, "jobtitle")
        };
        foreach (var key in envelope.Where(p => p.Value is null).Select(p => p.Key).ToList()) {
            envelope.Remove(key);
        }
        var claims = record.ValueKind == JsonValueKind.Object && record.TryGetProperty("claims", out var raw) && raw.ValueKind == JsonValueKind.Array
            ? raw
            : (JsonElement?)null;
        if (claims is { } list) {
            var granted = GrantedPermissions(list);
            envelope["permissions"] = new JsonObject {
                ["granted_count"] = granted.Count,
                ["total_claims"] = list.GetArrayLength(),
                ["granted"] = new JsonArray([.. granted.Select(g => (JsonNode)g)])
            };
            if (includeClaims) {
                envelope["claims"] = Trimmed(JsonSerializer.SerializeToNode(list));
            } else {
                envelope["hint"] = "Pass include_claims=true for HaloPSA's raw claims list.";
            }
        }
        return includeClaims && claims is not null ? ApiOutputLimiter.Render(envelope, "claims") : ToJson(envelope);
    }

    private static readonly string[] ClaimNameKeys = ["type", "claim_type", "claimtype", "name", "claim", "key"];
    private static readonly string[] ClaimValueKeys = ["value", "claim_value", "claimvalue", "granted", "allowed", "enabled", "access"];
    private static readonly HashSet<string> DeniedClaimValues = new(StringComparer.OrdinalIgnoreCase) {
        "", "false", "no", "n", "none", "deny", "denied", "off", "disabled"
    };
    private static readonly HashSet<string> GrantedClaimValues = new(StringComparer.OrdinalIgnoreCase) {
        "true", "yes", "y", "allow", "allowed", "granted", "on", "enabled"
    };

    internal static IReadOnlyList<string> GrantedPermissions(JsonElement claims) =>
        [.. claims.EnumerateArray()
            .Select(GrantedPermission)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)];

    private static string? GrantedPermission(JsonElement claim) {
        if (claim.ValueKind == JsonValueKind.String) {
            return Blank(claim.GetString());
        }
        if (claim.ValueKind != JsonValueKind.Object) {
            return null;
        }
        var name = ClaimNameKeys.Select(k => Blank(HaloPsaJson.String(claim, k))).FirstOrDefault(n => n is not null);
        if (name is null) {
            return null;
        }
        var value = ClaimValueKeys
            .Select(k => claim.TryGetProperty(k, out var v) ? v : default)
            .FirstOrDefault(v => v.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null));
        return value.ValueKind switch {
            JsonValueKind.True => name,
            JsonValueKind.Number => GrantedText(name, value.GetRawText()),
            JsonValueKind.String => GrantedText(name, value.GetString()!.Trim()),
            _ => null
        };
    }

    private static string? GrantedText(string name, string value) {
        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var level)) {
            return level switch {
                <= 0 => null,
                1 => name,
                _ => $"{name}: {value}"
            };
        }
        if (DeniedClaimValues.Contains(value)) {
            return null;
        }
        return GrantedClaimValues.Contains(value) ? name : $"{name}: {value}";
    }

    private static async Task<JsonElement?> SignedInAgentAsync(HaloPsaClient client, CancellationToken cancellationToken) {
        try {
            return await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Agent/me", null,
                [HaloPsaCacheTags.Collection("Agent")], cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound) {
            return null;
        }
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create an end user for a client. Refuses when the client already has a user with that email. HaloPSA can create " +
                 "a user while answering with an error, so the result comes from reading the client's users back; the call is never retried.")]
    public static Task<string> HalopsaCreateUser(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client ID")] int client_id,
        [Description("Full name; built from first_name and surname when omitted")] string? name = null,
        [Description("First name")] string? first_name = null,
        [Description("Surname")] string? surname = null,
        [Description("Email address (strongly recommended: it's how the new user is found again)")] string? email = null,
        [Description("Site ID; omit for the client's default site")] int? site_id = null,
        [Description("Phone number")] string? phone = null,
        [Description("Mobile number")] string? mobile = null,
        [Description("Job title")] string? job_title = null,
        CancellationToken cancellationToken = default) {
        var fullName = Blank(name) ?? Blank($"{first_name} {surname}")
            ?? throw new ToolInputException("name, or first_name and surname, is required");
        var user = new NewUser(client_id, fullName, site_id, Blank(first_name), Blank(surname), Blank(email), Blank(phone), Blank(mobile), Blank(job_title));
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            if (user.Email is { } address && await FindUsersAsync(client, user, cancellationToken).ConfigureAwait(false) is [var existing, ..]) {
                throw new ToolInputException(
                    $"Client {client_id} already has a user with {address} (id {HaloPsaJson.Int(existing, "id")}); nothing was created.");
            }

            HaloPsaApiException? postError = null;
            int? returnedId = null;
            try {
                var result = await client.PostAsync<JsonElement>("/api/Users", new[] { user }, cancellationToken: cancellationToken).ConfigureAwait(false);
                returnedId = HaloPsaJson.First(result) is { } saved ? HaloPsaJson.Int(saved, "id") : null;
            } catch (HaloPsaApiException ex) {
                postError = ex;
            }
            await client.InvalidateCacheAsync([HaloPsaCacheTags.Users, HaloPsaCacheTags.Client(client_id), HaloPsaCacheTags.Clients], cancellationToken).ConfigureAwait(false);

            var found = await FindUsersAsync(client, user, cancellationToken).ConfigureAwait(false);
            var match = found.FirstOrDefault(u => returnedId is null || HaloPsaJson.Int(u, "id") == returnedId);
            if (match.ValueKind == JsonValueKind.Undefined && found.Count > 0) {
                match = found[0];
            }
            if (match.ValueKind == JsonValueKind.Undefined) {
                if (postError is not null) {
                    throw postError;
                }
                return ToJson(new {
                    success = false,
                    user_id = returnedId,
                    message = "HaloPSA accepted the request but the user wasn't found when reading the client's users back. " +
                              "Check with halopsa_list_users before trying again."
                });
            }
            var userId = HaloPsaJson.Int(match, "id");
            return ToJson(new {
                success = true,
                user_id = userId,
                name = HaloPsaJson.String(match, "name"),
                client_id,
                verified_by_read_back = true,
                message = postError is null
                    ? $"User {userId} created (confirmed by reading it back)."
                    : $"HaloPSA answered with an error ({postError.Message}) but user {userId} exists: it was created. Don't retry."
            });
        }, cancellationToken);
    }

    private static async Task<IReadOnlyList<JsonElement>> FindUsersAsync(HaloPsaClient client, NewUser user, CancellationToken cancellationToken) {
        var parameters = new Dictionary<string, string> {
            ["client_id"] = user.ClientId.ToString(CultureInfo.InvariantCulture),
            ["search"] = user.Email ?? user.Name,
            ["includeinactive"] = "true",
            ["count"] = "50"
        };
        var data = await client.GetAsync<JsonElement>("/api/Users", parameters, cancellationToken).ConfigureAwait(false);
        return [.. HaloPsaJson.Rows(data).Where(u =>
            HaloPsaJson.Int(u, "client_id") is null || HaloPsaJson.Int(u, "client_id") == user.ClientId)
            .Where(u => user.Email is { } email
                ? string.Equals(HaloPsaJson.String(u, "emailaddress")?.Trim(), email, StringComparison.OrdinalIgnoreCase)
                : string.Equals(HaloPsaJson.String(u, "name")?.Trim(), user.Name, StringComparison.OrdinalIgnoreCase))];
    }
}
