using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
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
    [Description("Get an end user with their roles and contact details. Omit id for the signed-in user's own record (/Users/me), " +
                 "which also lists their effective permissions (claims).")]
    public static Task<string> HalopsaGetUser(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("User ID; omit for the signed-in user")] int? id = null,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = id is { } userId
                ? await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Users/{userId}",
                    new Dictionary<string, string> { ["includedetails"] = "true" }, [HaloPsaCacheTags.User(userId)], cancellationToken).ConfigureAwait(false)
                : await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Users/me", null, [HaloPsaCacheTags.Users], cancellationToken)
                    .ConfigureAwait(false);
            return RenderData(data, UserDetailFields);
        }, cancellationToken);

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
