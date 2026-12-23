# Migrating to 4.0

4.0 narrows the server to one job: letting an MCP client work with HaloPSA. The parts that ran their own AI or automation are gone, because MCP clients now do that themselves. In exchange it covers more of HaloPSA.

Change your settings **before** you upgrade: the server won't start with a removed toolset or tool name, and the Helm chart won't render with a removed feature turned on.

## What was removed

| Feature | Settings to remove | Helm values to remove |
|---------|--------------------|-----------------------|
| Workflow worker | `HALOPSA_WORKFLOW_*`, and the provider keys it used (`ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, `GITHUB_TOKEN`, `GEMINI_API_KEY`) | `halopsa.workflow` |
| Standalone proposals | `HALOPSA_PROPOSALS_ENABLED` | `halopsa.proposals` |
| Triggers | `HALOPSA_TRIGGERS_*` | `halopsa.triggers` |
| Headless `client_credentials` sign-in | `MCP_CLIENT_CREDENTIALS_ENABLED`, `MCP_SERVICE_CLIENT_ID`, `MCP_SERVICE_CLIENT_SECRET`, `HALOPSA_SERVICE_*` | `halopsa.clientCredentials` |
| Ticket Playbooks | `HALOPSA_PLAYBOOKS_*`, `HALOPSA_POSTGRES_CONNECTION` | `halopsa.playbooks`, `halopsa.postgres` |

With them went:

- the toolsets `workflow`, `triggers` and `playbooks`, and every `halopsa_workflow_*`, `halopsa_trigger*` and `halopsa_playbook*` tool
- the prompts `review_proposals` and `capture_playbook`
- the resources `halopsa://workflow/proposals`, `halopsa://triggers/routes` and `halopsa://playbooks/catalog`
- the `_playbooks` hint in ticket results, and the workflow, trigger and playbook metrics

The webhook receiver, event inbox (`events` toolset) and Claude Code channel stay.

## Upgrade steps

1. Decide what happens to pending proposals: approve or reject them on 3.x. An `approve WF-…` note does nothing in 4.0.
2. Copy out any playbooks you want to keep. 4.0 never opens the PostgreSQL database, so nothing in it is deleted, but nothing reads it either.
3. Take `workflow`, `triggers` and `playbooks` out of `MCP_TOOLSETS` (Helm `halopsa.toolsets`), and their tools out of `MCP_ENABLED_TOOLS`.
4. Remove the settings and Helm values above.
5. Upgrade, then have desktop (stdio) users sign in again.
6. In HaloPSA, disable the API application and service agent the worker or runners used, if nothing else uses them. Revoke the model API key.

## What changed

- **The tool list follows each user's HaloPSA access.** Every toolset is on by default, `sales` and `billing` included, and tools for areas HaloPSA refuses a user are left out of their list. You can drop `MCP_TOOLSETS` unless you use it to offer less. See [Tools follow the user's HaloPSA access](MCP-SURFACE.md#tools-follow-the-users-halopsa-access).
- **Desktop users sign in again once.** Desktop mode now acts only as a session created on its own sign-in page. Sessions from 3.x don't record that, so they aren't used.
- **Typed deletes ask first.** `halopsa_delete_appointment` and `halopsa_delete_timesheet_event` show the record and ask the user. On clients that can't ask, the first call returns a preview and a `confirmation_token`; repeat it with `confirm=true` and the token. `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true` refuses them on those clients.
- **Saves are read back.** The appointment, asset, user, KB article, client and site write tools return `read_back`, and `success` is false when HaloPSA didn't keep a value.
- **Raw API paths** can't percent-encode letters, digits, `-._~` or the characters `/ \ % ? #`. Query strings are unaffected.
- **Redirect allowlist.** An `http://localhost` or `http://127.0.0.1` entry in `MCP_DCR_ALLOWED_REDIRECT_URIS` now matches on any port.
- **User secrets** now work for every setting, not only some, when running from source. Environment variables still win.
- **Sign-in when HaloPSA is down** says so, instead of a generic error.

## New tools

- Tickets: `halopsa_ticket_summary`, `halopsa_list_ticket_approvals`, `halopsa_list_canned_texts`
- CRM: `halopsa_create_client`, `halopsa_update_client`, `halopsa_get_site`, `halopsa_create_site`, `halopsa_update_site`, `halopsa_get_contract`
- Sales: `halopsa_create_quote`, `halopsa_update_quote`
- Sales and billing: `halopsa_list_sales_orders`, `halopsa_get_sales_order`
- Billing: `halopsa_get_item`, `halopsa_get_recurring_invoice`, `halopsa_list_suppliers`, `halopsa_get_supplier`, `halopsa_list_purchase_orders`, `halopsa_get_purchase_order`

They're on by default. If you use `MCP_ENABLED_TOOLS`, add the ones you want.
