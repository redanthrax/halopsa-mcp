using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;

namespace HaloPsaMcp.Modules.Mcp;

internal static class McpSessionInstructions {
    private static readonly System.Text.CompositeFormat HttpUnauthenticatedFormat = System.Text.CompositeFormat.Parse(HttpUnauthenticatedTemplate);
    private static readonly System.Text.CompositeFormat DesktopUnauthenticatedFormat = System.Text.CompositeFormat.Parse(DesktopUnauthenticatedTemplate);
    private static readonly System.Text.CompositeFormat AuthenticatedFormat = System.Text.CompositeFormat.Parse(AuthenticatedTemplate);

    internal static string Build(AppConfig config, bool authenticated, McpHostMode mode, bool readOnly = false) {
        var loginUrl = HaloPsaMcpConstants.GetLoginUrl(config);
        if (authenticated) {
            return Authenticated(config, readOnly);
        }

        return mode == McpHostMode.DesktopStdio
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, DesktopUnauthenticatedFormat, loginUrl)
            : string.Format(System.Globalization.CultureInfo.InvariantCulture, HttpUnauthenticatedFormat, loginUrl);
    }

    internal static async Task<string> BuildForHttpSessionAsync(
        HttpContext context, AppConfig config, ITokenStore tokenStore, bool readOnly, CancellationToken cancellationToken) {
        if (await IsBearerSessionValidAsync(context, tokenStore, cancellationToken).ConfigureAwait(false)) {
            return Authenticated(config, readOnly);
        }

        var authenticated = await tokenStore.HasValidTokensAsync(cancellationToken).ConfigureAwait(false);
        return Build(config, authenticated, McpHostMode.Http, readOnly);
    }

    internal static async Task<bool> IsBearerSessionValidAsync(
        HttpContext context, ITokenStore tokenStore, CancellationToken cancellationToken) {
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrEmpty(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var token = authHeader["Bearer ".Length..];
        return await tokenStore.IsValidSessionAsync(token, cancellationToken).ConfigureAwait(false);
    }

    private static string Authenticated(AppConfig config, bool readOnly) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, AuthenticatedFormat, config.HaloPsa.Url)
        + (readOnly ? ReadOnlyNote : WriteNote)
        + TimeZoneNote();

    private static string TimeZoneNote() =>
        OrgTimeZone.Configured is { } zone
            ? $"\nThe organisation's time zone is {zone.Id}. HaloPSA stores datetimes in UTC: convert users' local times to UTC."
            : "";

    private const string AuthenticatedTemplate = """
        HaloPSA MCP session is active for {0}.
        Call halopsa_auth_status to confirm identity before sensitive operations.
        """;

    private const string WriteNote = """

        Ticket writes: halopsa_create_ticket and halopsa_add_action send no email unless you pass send_email (or email_to on an action), and an email needs the user's confirmation first. halopsa_add_action keeps the ticket's current status unless you pass new_status_id (an outcome's default status never applies on its own), so a note never reopens a closed ticket by accident. Status changes are read back: when HaloPSA's workflow keeps the old status, the result says so instead of claiming success. Use halopsa_list_lookups for status, outcome, category, priority, impact and urgency values, halopsa_get_ticket_type and halopsa_get_outcome for the fields a ticket type's or outcome's form marks mandatory.
        """;

    private const string ReadOnlyNote = """

        This server is read-only (HALOPSA_READ_ONLY=true): tools that change HaloPSA refuse.
        """;

    private const string DesktopUnauthenticatedTemplate = """
        AUTHENTICATION REQUIRED — no HaloPSA session is active.

        On this first connection you must help the user sign in before any other HaloPSA tool:
        1. Immediately tell the user they need to sign in to HaloPSA.
        2. Give them this login URL: {0}
        3. Ask them to open it in a browser and complete sign-in (a browser window may already have opened).
        4. After they confirm sign-in, call halopsa_auth_status; proceed only when authenticated=true.

        Do not call halopsa_query or ticket tools until authentication succeeds.
        """;

    private const string HttpUnauthenticatedTemplate = """
        AUTHENTICATION REQUIRED — authorize this MCP connection before using HaloPSA tools.
        Your MCP client should complete OAuth using the server's protected-resource metadata.
        Browser login URL: {0}
        After connecting, call halopsa_auth_status to verify authenticated=true.
        """;
}
