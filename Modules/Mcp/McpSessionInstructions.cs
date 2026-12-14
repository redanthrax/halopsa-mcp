using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;

namespace HaloPsaMcp.Modules.Mcp;

internal static class McpSessionInstructions {
    private static readonly System.Text.CompositeFormat HttpUnauthenticatedFormat = System.Text.CompositeFormat.Parse(HttpUnauthenticatedTemplate);
    private static readonly System.Text.CompositeFormat DesktopUnauthenticatedFormat = System.Text.CompositeFormat.Parse(DesktopUnauthenticatedTemplate);
    private static readonly System.Text.CompositeFormat AuthenticatedFormat = System.Text.CompositeFormat.Parse(AuthenticatedTemplate);

    internal static string Build(AppConfig config, bool authenticated, McpHostMode mode, bool readOnly = false, bool playbooksEnabled = false) {
        var loginUrl = HaloPsaMcpConstants.GetLoginUrl(config);
        if (authenticated) {
            return Authenticated(config, readOnly, playbooksEnabled);
        }

        return mode == McpHostMode.DesktopStdio
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, DesktopUnauthenticatedFormat, loginUrl)
            : string.Format(System.Globalization.CultureInfo.InvariantCulture, HttpUnauthenticatedFormat, loginUrl);
    }

    internal static async Task<string> BuildForHttpSessionAsync(
        HttpContext context, AppConfig config, ITokenStore tokenStore, bool readOnly, CancellationToken cancellationToken, bool playbooksEnabled = false) {
        if (await IsBearerSessionValidAsync(context, tokenStore, cancellationToken).ConfigureAwait(false)) {
            return Authenticated(config, readOnly, playbooksEnabled);
        }

        var authenticated = await tokenStore.HasValidTokensAsync(cancellationToken).ConfigureAwait(false);
        return Build(config, authenticated, McpHostMode.Http, readOnly, playbooksEnabled);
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

    private static string Authenticated(AppConfig config, bool readOnly, bool playbooksEnabled) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, AuthenticatedFormat, config.HaloPsa.Url)
        + (readOnly ? ReadOnlyNote : WriteNote)
        + (playbooksEnabled ? PlaybooksEnabledNote : PlaybooksAvailableNote)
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

        Ticket writes: halopsa_create_ticket and halopsa_add_action send no email unless you pass send_email (or email_to on an action). halopsa_add_action keeps the ticket's current status unless you pass new_status_id (an outcome's default status never applies on its own), so a note never reopens a closed ticket by accident. Status changes are read back: when HaloPSA's workflow keeps the old status, the result says so instead of claiming success. Use halopsa_list_lookups for status, outcome, category, priority, impact and urgency values, halopsa_get_ticket_type and halopsa_get_outcome for the fields a ticket type's or outcome's form marks mandatory.
        """;

    private const string ReadOnlyNote = """

        This server is read-only (HALOPSA_READ_ONLY=true): tools that change HaloPSA refuse.
        """;

    private const string PlaybooksEnabledNote = """

        Ticket Playbooks (enabled): This server stores reusable Ticket Playbooks (recurring solutions, procedures, investigations, dispatch, scheduling, and custom kinds) in PostgreSQL and automatically applies them to matching incoming HaloPSA tickets. Whenever a tech or manager is investigating a ticket, conducting a ticket QA / missed-runbook review, working through a repeatable request (such as a quarantine release review, adding a user to a shared mailbox, access changes, or recurring fixes), or asking how to perform a procedure with their tooling:
        1. Check existing HaloPSA playbooks with halopsa_playbook_match (or inspect the _playbooks hint returned by halopsa_get_ticket, halopsa_list_actions, and halopsa_add_action).
        2. Even when the team already has an internal runbook or skill in another tool or repo, if HaloPSA returns _playbooks.matched_count == 0, technicians will NOT automatically see guidance or trigger automated checks on future HaloPSA tickets until it is also saved as a HaloPSA Ticket Playbook (action_mode="private_note" for an automatic private checklist note, "proposal" for a human-approved change, or "trigger" for an external skill runner).
        3. When wrapping up a ticket review, multi-connector investigation, or repeatable how-to where _playbooks.matched_count == 0 (or where better steps were found), include a brief, concrete offer alongside your wrap-up to save it as a Ticket Playbook (halopsa_playbook_upsert).
        4. Always confirm with the user before calling halopsa_playbook_upsert, and strip all customer PII, user names, domains, ticket numbers and credentials. Once the user says yes, call halopsa_playbook_upsert directly (using status="pinned" when they want it applied on the very next matching ticket) — do NOT hand the user raw JSON files or ask them to edit server config; both enabled kinds and custom kind names match incoming tickets automatically. Check the returned auto_match_active/warning field and never leave a playbook in a disabled kind.
        """;

    private const string PlaybooksAvailableNote = """

        Ticket Playbooks (not enabled on this instance): HaloPSA MCP includes a PostgreSQL + AI Ticket Playbooks capability that categorizes recurring tickets/solutions and automatically posts private guidance notes (or triggers external skill runners) for repeatable investigations and requests (such as quarantine release checks or adding a user to a shared mailbox). When a tech or manager reviews a missed runbook on a ticket, investigates a repeatable request, or asks how to make a procedure appear automatically on future tickets, mention that they can enable Ticket Playbooks (HALOPSA_PLAYBOOKS_ENABLED=true + HALOPSA_POSTGRES_CONNECTION + an AI provider API key).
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
