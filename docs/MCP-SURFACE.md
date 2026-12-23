# Complete HaloPSA MCP Surface

This document is the complete reference for every MCP capability exposed by **HaloPSA MCP Server**: all tools and toolsets, HaloPSA write semantics, the instance-derived OpenAPI catalog and risk-tier write policy, MCP prompts, resources & URI templates, completions, subscriptions, progress/elicitation, and protocol limits.

- Looking for worked examples? See the **[Usage Guide](USAGE-GUIDE.md)**.
- Looking for deployment & environment setup? See **[Setup & Deployment Guide](SETUP.md)** (Local, Docker, Kubernetes).

## Contents

- [Tools and toolsets](#tools-and-toolsets)
  - [Write semantics](#write-semantics)
  - [core](#core)
  - [api](#api)
  - [tickets](#tickets)
  - [crm](#crm)
  - [assets](#assets)
  - [time](#time)
  - [kb](#kb)
  - [reporting](#reporting)
  - [sales](#sales)
  - [billing (read-only)](#billing-read-only)
  - [events (default with webhook receiver)](#events-default-with-webhook-receiver)
  - [Reporting table relationships](#reporting-table-relationships)
- [Raw API catalog and the write policy](#raw-api-catalog-and-the-write-policy)
  - [API operation catalog](#api-operation-catalog)
  - [Raw API tools and the write policy](#raw-api-tools-and-the-write-policy)
- [MCP prompts](#mcp-prompts)
- [MCP resources, templates, completions, subscriptions, progress and elicitation](#mcp-resources-templates-completions-subscriptions-progress-and-elicitation)
- [MCP protocol and limits](#mcp-protocol-and-limits)

---

## Tools and toolsets

Tools are grouped into toolsets. `MCP_TOOLSETS` picks the toolsets a deployment offers (by default every one, except that `events` needs `HALOPSA_WEBHOOK_SECRET` in HTTP mode), so set it only to offer less, e.g. `MCP_TOOLSETS=core,tickets,crm`. `MCP_ENABLED_TOOLS` narrows that further to the listed tools. An unknown toolset, an unknown tool name (including a removed one), or a tool whose toolset isn't enabled stops the server at startup. Tools outside the selection aren't listed and refuse calls.

### Tools follow the user's HaloPSA access

Each user sees only the tools for areas HaloPSA lets them read. When a signed-in client lists the tools, the server sends one small read per area (such as suppliers, quotes or the knowledge base). If HaloPSA answers 403, that area's tools are left out, including the ones that write.

- The answer is kept for an hour per sign-in, so a role change shows up within the hour, or at the next sign-in.
- After a timeout or any other error the tools stay listed, and the server checks again a minute later.
- HaloPSA has no safe way to check write access in advance. A listed write tool can still be refused, and the result says so.
- Lookups, ticket types, outcomes, canned texts, SLAs, `halopsa_get_user`, the schema tools and the `core`, `api` and `events` tools are always listed.
- In desktop mode a client may list the tools before sign-in, when nothing can be checked. After the next tool call once you're signed in, the server tells the client to list them again; one that ignores this shows every tool until it reconnects.
- This only shapes the list. HaloPSA's permissions still decide every call.

Parameters are `snake_case`. The letters after each tool are its MCP annotations, taken from the code: **R** read-only (`readOnlyHint`), **D** destructive (`destructiveHint`), **I** idempotent (`idempotentHint`), **O** open world (`openWorldHint`: it calls HaloPSA rather than local data). **W** marks tools that change HaloPSA, which `HALOPSA_READ_ONLY=true` refuses. Tools with neither R nor W change only server-side state: the cache, the event inbox, or a workflow proposal.

### Write semantics

The ticket tools build in how HaloPSA really behaves:

- **No email unless asked.** `halopsa_add_action` always sends `sendemail:false` unless you pass `send_email=true` or `email_to`; `hiddenfromuser` alone doesn't stop an outcome's email. `halopsa_create_ticket` sends `sendack:false` unless `send_email=true`.
- **The user confirms emails.** When either tool would send one, the server shows the recipients, the ticket and the content and asks the user first. If the client can't ask, the first call changes nothing and returns a preview and a single-use `confirmation_token`. `HALOPSA_API_MAX_TIER=side-effect` turns this off, and `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true` refuses the email when the client can't ask.
- **Tenant rules run.** `dont_do_rules` is never sent, so the tenant's rules apply to every write.
- **Status is always explicit.** `halopsa_add_action` always sends `new_status`: the ticket's current status unless you pass `new_status_id`. An outcome's default status (such as a waiting status that pauses the SLA and auto-closes the ticket) never applies on its own, and a note on a closed ticket keeps it closed.
- **Status changes are read back.** Close or reopen with the closing or reopening outcome plus `new_status_id`. HaloPSA silently drops a status the ticket's workflow step doesn't allow, so the ticket is read back and the result reports `status.applied=false` instead of success. `halopsa_update_ticket` reads the ticket back too and lists fields HaloPSA saved differently (`not_applied`); `halopsa_create_ticket` does the same with the saved ticket it returns.
- **Saved records are read back.** The client, site, user, asset, appointment, KB article and quote tools re-read the record, bypassing the cache. `read_back` lists fields that don't have the value sent (`not_applied`, which makes `success` false), fields HaloPSA doesn't return (`not_reported`), or why the read-back failed.
- **Attachments are data URIs.** Files go to HaloPSA as `data:<type>;base64,…`; plain base64, which HaloPSA silently drops, is converted first.
- **Paging and filters.** Every list tool takes `limit` (1-500) and returns `count`, `more_available` (with a `hint`) and the rows under a named key. Lists page with `pageinate=true`, `page_no` and `page_size` (at most 100), stop at the first short page, are cut to `limit` even when HaloPSA ignores the paging, and drop rows that don't match a filter HaloPSA ignored (`dropped_by_recheck`). HaloPSA ignores `user_id` on assets, so `halopsa_list_assets` narrows by the user's name and checks each asset's users.
- **Bad arguments are named.** A missing required argument or one of the wrong JSON type is refused before anything reaches HaloPSA, as `Invalid request: id is required.` or `Invalid request: limit must be an integer.` (numbers sent as strings are accepted).
- **HaloPSA's reason is shown.** When HaloPSA refuses a request with a 4xx, the error includes its message (for example `POST /api/Actions failed (400): Resolution Category is mandatory`), cleaned, with secret-like values masked and cut to 300 characters. A 403 without a message says it's a permission problem: `GET /api/Opportunities failed (403): your HaloPSA account isn't allowed to do this (check the agent's role or the API application's permissions).` 5xx bodies, HTML and stack traces are never shown.
- **Outcome fields.** An outcome's form can mark fields mandatory, but HaloPSA's API doesn't always enforce that, so `halopsa_add_action` sends only what you pass. When HaloPSA refuses an action for a mandatory field, the error lists the fields the outcome marks mandatory and their parameters (outcome definitions are cached as reference data).
- **No blind retries.** Writes are never retried. HaloPSA can create a user while answering with an error, so `halopsa_create_user` reads the client's users back and reports what exists.
- **Read-only mode.** With `HALOPSA_READ_ONLY=true` every tool marked W refuses, as do `halopsa_api_invoke` and `halopsa_setup_cache_webhook` with `confirm=true`. Claiming and completing [inbox events](../README.md#event-inbox) still work: they change only the inbox, not HaloPSA.

### core

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_setup` | R I | **Desktop stdio.** Local setup checks, session status, login URL and next steps. |
| `halopsa_auth_status` | R I O | Authentication status, the signed-in agent, this server's login URL and the cache webhook's state. Call first. |
| `halopsa_whoami` | R I O | The access token's identity claims and scopes; `probe_permissions=true` also probes endpoints (including sales, quotes, projects, timesheets and feedback) and reports allow/deny per capability. |
| `halopsa_clear_cache` | I | Clear the caller's cached reads. Not listed when `HALOPSA_CACHE=off`. |
| `halopsa_setup_cache_webhook` | W I O | Check, create or repair the HaloPSA webhook that evicts the read cache. Previews, then asks the user to apply it when the client supports elicitation. Otherwise the preview returns a single-use `confirmation_token` (bound to the previewed change and the session, valid 5 minutes), and a repeat call with `confirm=true` and the token applies it; `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true` refuses it instead. |

### api

For endpoints the typed tools don't cover. See [Raw API catalog and the write policy](#raw-api-catalog-and-the-write-policy).

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_api_search` | R I | Search the API operation catalog (`query`, optional `area`, `method`, `tier`); each hit shows its risk tier and whether the policy allows it. |
| `halopsa_api_describe` | R I | Parameters, paging, wrapper key and body fields of one operation (`op`, optional `fields` substring filter). |
| `halopsa_api_get` | R I O | GET any catalog endpoint (`endpoint`, optional `query`, `page`, `page_size`). Cached, secrets redacted. |
| `halopsa_api_invoke` | W D O | POST or DELETE (`endpoint`, `method`, `body`, `confirm`, `confirmation_token`). Body checked against the catalog; side-effect, admin and destructive operations need a confirmed second call. |

### tickets

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_tickets` | R I O | Tickets by `status_id`, `client_id`, `site_id`, `agent_id`, `user_id`, `ticket_type_id`, `open_only` or `search`; `limit` up to 500. `details` is a plain-text excerpt of about 240 characters (`…` when cut); `halopsa_get_ticket` has the full text. |
| `halopsa_get_ticket` | R I O | One ticket's details. |
| `halopsa_create_ticket` | W O | Create a ticket: `summary`, `details`, client/site/user, agent/team, `ticket_type_id`, priority, `category_1`..`category_4` (text), `impact`, `urgency`, `custom_fields`, `attachments`, `send_email` (needs confirmation: `confirm`, `confirmation_token`). |
| `halopsa_update_ticket` | W I O | Change the fields you pass; reads the ticket back. Status changes go through `halopsa_add_action`. |
| `halopsa_list_actions` | R I O | A ticket's actions, with each one's old and new status; `limit` up to 500 (default 20). |
| `halopsa_add_action` | W O | Note, time, status change, email or files on a ticket: `ticket_id`, `outcome_id`, `note`, `time_taken`, `new_status_id`, `hidden_from_user`, `send_email`, `email_to` (an email needs confirmation: `confirm`, `confirmation_token`), `attachments`, plus the outcome's fields: `category_1`..`category_4` (`new_category1..4`, text) and `fields` for other action fields (checked against HaloPSA's Actions schema). Only what you pass is sent. |
| `halopsa_get_outcome` | R I O | An outcome's default status and email, and its action fields with which its form marks mandatory (`mandatory_on_form`; not always enforced by the API) and the `halopsa_add_action` parameter for each. |
| `halopsa_list_lookups` | R I O | Values by `kind`: `status` (with auto-close and SLA-hold settings), `ticket_type`/`request_type`, `outcome` (with default status and email), `category` (`list` 1-4), `priority` (per SLA), `impact`, `urgency`, `team`, or `lookup` by `lookup_id`. |
| `halopsa_get_ticket_type` | R I O | A ticket type's agent form: fields, which the form marks mandatory (`mandatory_on_form`), the `halopsa_create_ticket` parameter for each, choice values, expanded field groups and category restrictions. |
| `halopsa_list_attachments` | R I O | A ticket's attachments; rows for other tickets are dropped. |
| `halopsa_upload_attachment` | W O | Attach a file (base64 or data URI) to a ticket; hidden from the end user unless `visible_to_user=true`. |
| `halopsa_download_attachment` | R I O | Download an attachment through HaloPSA's short-lived link (no credentials, HTTPS on the HaloPSA host or `HALOPSA_ATTACHMENT_HOSTS`, no redirects, `HALOPSA_ATTACHMENT_MAX_BYTES`). Images return as images and other files as embedded resources up to the inline limits (`HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES`, `HALOPSA_ATTACHMENT_INLINE_BYTES`), larger ones as name, type and size only; text returns as text. |
| `halopsa_link_tickets` | W I O | Link a child/duplicate ticket to a parent ticket (`parent_id`), then read the child ticket back to confirm. |
| `halopsa_ticket_summary` | R I O | Open tickets counted in one call: total, past their fix-by date, unassigned and stale (`stale_days`, default 7), with the same counts by client, agent, team, priority and status (`top` of each). Optional `client_id`, `agent_id`. Leaves out projects and opportunities. |
| `halopsa_list_ticket_approvals` | R I O | A ticket's approvals (`ticket_id`), or those waiting for the signed-in agent. |
| `halopsa_list_canned_texts` | R I O | Saved reply templates you can use, with their text; `search`, `limit`. |
| `halopsa_list_slas` | R I O | SLA definitions (`/SLA`, reference-cached; also in `reporting`). |

### crm

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_clients` | R I O | Clients; `search`, `include_inactive`, `limit`. |
| `halopsa_get_client` | R I O | One client. |
| `halopsa_create_client` | W O | Create a client with its first site and an optional main contact; never sends the welcome email. |
| `halopsa_update_client` | W I O | Update a client by ID; only fields you pass are sent. |
| `halopsa_list_sites` | R I O | A client's sites; `limit`. |
| `halopsa_get_site` | R I O | One site with its addresses. |
| `halopsa_create_site` | W O | Create a site for a client, with phone, address, SLA and notes. |
| `halopsa_update_site` | W I O | Update a site by ID; address lines you leave out keep their text. |
| `halopsa_list_users` | R I O | End users by `client_id`, `site_id` or `search`. |
| `halopsa_get_user` | R I O | One end user with roles; without `id`, whoever is signed in (`/Agent/me`, or `/Users/me` for an end user): a compact identity labelled by `identity` with the names of the granted permissions; `include_claims=true` adds the raw claims list. |
| `halopsa_create_user` | W O | Create an end user for a client; refuses a duplicate email and confirms by reading back. |
| `halopsa_update_user` | W I O | Update an existing end user by ID; only fields you pass are sent. |
| `halopsa_list_agents` | R I O | Agents; `search`, `limit`. |
| `halopsa_list_contracts` | R I O | Client contracts with budget and usage hours; `client_id`, `search`, `limit`. |
| `halopsa_get_contract` | R I O | One contract with its details; `include_periods` adds its billing periods. |

### assets

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_assets` | R I O | Assets by `client_id`, `site_id`, `user_id` or `search`. |
| `halopsa_get_asset` | R I O | One asset. |
| `halopsa_create_asset` | W O | Create an asset (`assettype_id`, `client_id`, `inventory_number`, optional site/status/key fields/notes). |
| `halopsa_update_asset` | W I O | Update an existing asset by ID; only fields you pass are sent. |

### time

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_get_timesheet` | R I O | A timesheet day with its entries, by `id` or by `agent_id` and `date`; `id=0` means none exists for that date. |
| `halopsa_create_timesheet` | W O | Create a timesheet day for an agent (`agent_id`, `date`, optional `start_time`, `end_time`, `utc_offset`). |
| `halopsa_update_timesheet` | W I O | Shift times, or submit, approve, reject or revert a timesheet. |
| `halopsa_list_timesheet_events` | R I O | Time entries for a UTC date range (`start_date`, `end_date`, optional `agent_id`). |
| `halopsa_upsert_timesheet_event` | W O | Create (`id=0`) or update a time entry (`ticket_id`, `agent_id`, `start_date`, `end_date`, `time_taken`, `note`, `subject`, `client_id`, `site_id`). |
| `halopsa_delete_timesheet_event` | W D I O | Delete a time entry. Previews it and asks the user first, like `halopsa_delete_appointment`. |
| `halopsa_list_appointments` | R I O | Appointments by `agent_id` and a UTC date range; `limit`. |
| `halopsa_create_appointment` | W O | Create an appointment (ISO 8601 UTC `start_date`/`end_date`, `subject`; defaults `agent_id` to the signed-in agent). |
| `halopsa_update_appointment` | W I O | Update an existing appointment by ID; only fields you pass are sent. |
| `halopsa_delete_appointment` | W D I O | Delete an appointment by ID. Shows the appointment and asks the user first when the client can; otherwise the first call returns a preview and a single-use `confirmation_token` for a second call with `confirm=true`. |

### kb

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_kb_articles` | R I O | Knowledge base articles; `search`, `limit`. Article text (`description`, `resolution`, `notes`) is an excerpt; `halopsa_get_kb_article` has it in full. |
| `halopsa_get_kb_article` | R I O | One article. |
| `halopsa_create_kb_article` | W O | Create a knowledge base article (`name` plus `description`, `resolution` or `notes`, optional `type`, `tags`, `inactive`). |
| `halopsa_update_kb_article` | W I O | Update an existing knowledge base article by ID; only fields you pass are sent. |

### reporting

The server ships an offline dump of the reporting database schema in `schema/catalog.json` (845 tables, 15 domains) for planning SQL cheaply: drill domains → tables → columns rather than dumping 3 MB into context. The schema folder is auto-copied next to the binary at build/publish. Point `HALOPSA_SCHEMA_PATH` at a `catalog.json` file if you keep it elsewhere.

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_query` | R I O | **Primary analysis tool.** SQL SELECT against the reporting database, for counts, aggregation, date filtering and survey analysis. All datetimes are UTC. |
| `halopsa_get_schema` | R I O | Schema cheat sheet with live status and agent IDs and example queries. Call before writing SQL. |
| `halopsa_db_catalog` | R I | Browse the schema catalog: domains (no arguments), tables (`domain`, `search`), one table's columns and foreign keys (`table`, `column_search`), or tables and columns matching `search`. |
| `halopsa_db_reference` | R I | The reference guide (`schema/reference.md`), or with `domain` that domain's Mermaid ERD. |
| `halopsa_get_contract_utilisation` | R I O | Agreement hours charged per client and contract for a UTC date range, with entitlement and overage. |
| `halopsa_list_reports` | R I O | Saved report definitions; `search`, `limit`. Any `sql` is an excerpt; `halopsa_get_report_definition` has it in full. |
| `halopsa_get_report_definition` | R I O | A report's parameters, SQL and layout. |
| `halopsa_run_report` | R I O | Run a saved report (`GET /Report/{id}?loadreport=true`) and return its rows; `start_date`/`end_date` set the reporting period, also `reporting_period`, `client_id`, `limit` up to 500. |
| `halopsa_list_surveys` | R I O | Customer satisfaction feedback (`/Feedback`), newest first; optional `ticket_id`, `limit` up to 500. |

### sales

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_projects` | R I O | Projects from the reporting database (`client_id`, `search`, `open_only`, `limit`). |
| `halopsa_list_opportunities` | R I O | Sales opportunities by `client_id` or `search`; `limit`. `details` is an excerpt. |
| `halopsa_list_quotes` | R I O | Quotes by `client_id`, `ticket_id`, `open_only` or `search` (also in `billing`). |
| `halopsa_get_quote` | R I O | One quote with its contact, PO reference and lines (also in `billing`). |
| `halopsa_create_quote` | W O | Create a quote with its lines (`name`, `quantity`, `price`, optional `cost`, `item_id`, `description`, `note`). Pass `user_id` too: HaloPSA can refuse a quote without a contact. Never sent to the customer. The lines are read back too. |
| `halopsa_update_quote` | W I O | Update a quote's title, contact, ticket, expiry date, customer reference or note. Lines, status and sending are left to HaloPSA. |
| `halopsa_list_sales_orders` | R I O | Sales orders by `client_id`, `ticket_id`, `open_only`, `needs_ordering`, `needs_invoicing` or `search` (also in `billing`). |
| `halopsa_get_sales_order` | R I O | One sales order with its lines (also in `billing`). |

### billing (read-only)

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_invoices` | R I O | Invoices by `client_id`, `ticket_id`, invoice date range or `search`. |
| `halopsa_list_recurring_invoices` | R I O | Recurring invoices by `client_id`, `contract_id`, `search` or `include_inactive`. |
| `halopsa_get_recurring_invoice` | R I O | One recurring invoice with its lines and schedule. |
| `halopsa_get_invoice` | R I O | One invoice with its lines. |
| `halopsa_list_items` | R I O | Item catalogue with prices; `search`, `recurring_only`. |
| `halopsa_get_item` | R I O | One catalogue item. |
| `halopsa_list_suppliers`, `halopsa_get_supplier` | R I O | Suppliers by `search` or `include_inactive`, and one supplier. Portal credentials are redacted. |
| `halopsa_list_purchase_orders`, `halopsa_get_purchase_order` | R I O | Purchase orders by `supplier_id`, `client_id`, `ticket_id`, `open_only`, `awaiting_approval` or `search`, and one with its lines. |
| `halopsa_list_quotes`, `halopsa_get_quote`, `halopsa_list_sales_orders`, `halopsa_get_sales_order` | R I O | As in `sales`. |

### events (default with webhook receiver)

On by default when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode; otherwise add it with `MCP_TOOLSETS=default,events`. See [Event inbox](../README.md#event-inbox).

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_events_list` | R I | Inbox events, oldest first: `since` (ISO 8601), `type` (`ticket`, `client`, `site`, `user`, `asset`, `ticket_type`, `unknown`), `status` (`new`, `claimed`, `completed`, `open` = new and claimed, the default, or `all`), `limit` (1-200, default 50). |
| `halopsa_events_claim` | I | Claim an event (`id`). Refused while someone else holds an unexpired claim; claiming your own renews it. |
| `halopsa_events_complete` | I | Mark an event handled (`id`, optional `note` up to 500 characters). Your own claim or an unclaimed event only. |

### Reporting table relationships

The schema includes helpers for common table relationships:

- **faults.faultid** → **actions.faultid** (ticket actions and updates)
- **faults.faultid** → **timesheet.faultid** (work time logged against tickets)
- **faults.faultid** → **feedback.FBFaultID** (customer satisfaction surveys)
- **faults.Requesttype** → **requesttype.RTid** (request type configurations)

Use `halopsa_get_schema` to see example queries for joining these tables.

---

## Raw API catalog and the write policy

### API operation catalog

At startup, in the background, the server builds a catalog of every HaloPSA API operation from the instance's own OpenAPI spec (`{HALOPSA_URL}/api/swagger/v2/swagger.json`, public, about 5 MB). The spec isn't shipped in this repo, so the catalog always matches the instance's version. `HALOPSA_SPEC_FILE` reads a local copy instead.

Each operation is keyed `METHOD /path` (for example `GET /Tickets/{id}`) and records its area (HaloPSA tags are database table names, so `Faults` becomes `Tickets`, `Area` becomes `Client`, `Device` becomes `Asset`), parameters, body (none, object or array of objects, with a flattened field list), paging style (`pageinate`, `paginate` or `page`), the list wrapper key (`tickets`, `clients`, ...) and a risk tier: `read`, `read-sensitive` (GETs on secrets and configuration such as `/Control`, mailboxes and integration `*Details`), `write`, `side-effect` (POSTs that void, process, approve, send, import or run something), `admin` (POSTs to configuration areas), `destructive` (DELETEs) and `blocked` (API application management under `/Application`, reads included; login tokens, impersonation, key vault, credentials, internal test endpoints, `POST /Report*`). Tiers are conservative heuristics; the overlay is where they're corrected. The [raw API tools](#raw-api-tools-and-the-write-policy) search and call the catalog under the write policy.

A small overlay embedded in the server (`Modules/HaloPsa/Catalog/api-overlay.json`) fills gaps in the spec: tag aliases and search synonyms, paging and filter parameters the spec leaves out of common list endpoints, wrapper keys, tier rules, the block list, and endpoints the spec omits (`off_spec`, empty at the moment).

**Caching.** The built catalog, not the spec, is cached gzip-compressed and keyed by the spec's SHA-256: in Redis (`halopsa:api-catalog:*`, kept 7 days) when a Redis connection is configured, otherwise in an `api-catalog` folder next to the token store. A catalog fetched less than 24 hours ago is reused on restart, and by other replicas, without fetching the spec. After 24 hours the spec is fetched again and the catalog is rebuilt only if its hash changed. Nothing persisted or logged holds the spec's `servers` or the instance URL.

**Failure.** If the spec can't be fetched or parsed, the server logs one warning, retries hourly and keeps serving everything else; a catalog loaded earlier stays in use. The state (`loaded`, `loading`, `unavailable` or `disabled`), operation count, source, spec hash, API version and load time appear under `checks.api_catalog` in `/ready` when `MCP_READY_VERBOSE=1`, and in the startup log. While there's no catalog, the raw API tools say why and refuse the call.

### Raw API tools and the write policy

Four tools reach every HaloPSA REST operation the typed tools don't cover, keeping reads and writes separately approvable in MCP clients:

1. `halopsa_api_search` finds operations (`query`, optional `area`, `method`, `tier`) and shows each hit's tier and whether the policy allows it.
2. `halopsa_api_describe` shows one operation (`op`, e.g. `POST /Actions`): parameters, paging, wrapper key and body fields, common fields first; `fields` filters by substring.
3. `halopsa_api_get` (`readOnlyHint`) runs GETs. `page` and `page_size` (at most 100) become `pageinate=true&page_no=…&page_size=…` on endpoints with that paging style; other query parameters go in `query`.
4. `halopsa_api_invoke` (`destructiveHint`) runs POSTs and DELETEs (HaloPSA's API has no PUT; updates are POSTs with the record's `id`).

Both GET and invoke match the path to a catalog operation, refuse anything outside `/api/`, `..`, percent-encoded letters or slashes in the path, absolute URLs and writes to `/api/Report*` (use `halopsa_query` or `halopsa_run_report`), and redact secret-like fields in what they return: any property, at any depth, whose name contains password, passwd, passphrase, secret, token, API key, private key, connection string, credential, access key, signing key, encryption key or shared key (ignoring case, spaces and underscores) shows `[redacted]`; nulls, booleans and empty strings are left as they are. Output over about 150,000 characters is trimmed: lists keep their first records, then long text values are cut, with a `truncated` note.

`halopsa_api_invoke` checks the body against the catalog before sending it: a single object is wrapped in an array where the operation takes one; unknown top-level properties are refused with "did you mean" suggestions, because HaloPSA silently drops them; values must fit the field's type (string, number, boolean, object or array); and string values of any property whose name contains `sql`, at any depth, must pass the `halopsa_query` SQL guard.

**Tiers and defaults**

| Tier | Examples | Default |
|------|----------|---------|
| `read` | `GET /Tickets`, `GET /Invoice/{id}` | Allowed, cached |
| `read-sensitive` | `GET /Control`, mailboxes, integration `*Details` | Allowed, never cached, secrets redacted |
| `write` | `POST /Tickets`, `POST /Actions` | Allowed |
| `side-effect` | `POST /Invoice/{id}/void`, anything that processes, approves, sends, imports or runs; any `write` whose body sets a send flag | Two-step confirmation |
| `admin` | `POST /Webhook`, `POST /Workflow`, other configuration areas | Off; `HALOPSA_API_ALLOW_ADMIN=true` enables it with confirmation |
| `destructive` | every DELETE | Off; `HALOPSA_API_ALLOW_DELETE=true` enables it with confirmation |
| `blocked` | `/Application` (all methods), login tokens, impersonation, key vault, credentials, `POST /Report*` | Never, unless `HALOPSA_API_ALLOW` names it |

**Send flags.** A `write` whose body sets `sendemail`, `sendack`, `send_survey`, `sendsms`, `smsto`, `sendwelcomeemail`, `send_remoteinvite`, any `emailto*`, `isBulkEmail`, `new_bulkemail` or `bulkemail_*` to a truthy value (`true`, a non-zero number, a non-empty string other than `false`/`0`/`no`) becomes `side-effect`, because HaloPSA then emails, texts or surveys someone. `"sendemail": false` stays a plain write. The list lives in the overlay (`side_effect_body_flags`).

**Switches.** `HALOPSA_API_MAX_TIER` (default `write`) is the highest tier that runs without confirmation: tiers above it need confirmation, and GETs above it are refused because reads have no confirmation step. Admin and delete stay off without their switches whatever the max tier. `HALOPSA_READ_ONLY=true` refuses every POST and DELETE. `HALOPSA_API_ALLOW` and `HALOPSA_API_DENY` take comma-separated globs matched against the operation's path template (`/Tickets/{id}`), optionally with a method (`POST /Actions`); `*` matches anything, including `/`, and a leading `/api` is ignored. Deny wins. When `HALOPSA_API_ALLOW` is set, only matching operations are reachable, so add `*` to keep everything else (`HALOPSA_API_ALLOW=*,/KeyVault`). Invalid values stop the server at startup.

**Unblocking is dangerous.** Blocked operations open only to an allow pattern whose first path segment has no wildcard (`/Application`, `/Application/*`; never `*` or `/App*`), and writes to them still need confirmation. They're blocked because they hand out or change credentials, API applications, impersonation and encryption: anyone who can use the MCP connector could then mint access that outlives their session or escalate to another identity. Unblock one only for a specific, time-limited job, and never on a shared connector.

**Confirmation.** When the MCP client supports form elicitation, the server asks the user itself: the prompt shows the request, its tier and why, the target record and the redacted body, and the write runs only if the user confirms. On those clients `confirm=true` and `confirmation_token` from the model are ignored, and no result carries a token. On other clients, a call that needs confirmation changes nothing and returns a dry run: the operation, its tier and why, the target record when the path or a single body item has an id (fetched fresh, redacted and trimmed), the validated body and a `confirmation_token`. Show it to the user; to execute, repeat the identical call with `confirm=true` and the token. The token proves a dry run was returned, not that a person saw it: set `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true` to withhold it and refuse these writes on clients that can't ask. Tokens last 5 minutes, work once, and are bound to the method, normalised path and query, a hash of the validated body, and the caller's sign-in session, so a token for another body, path or session is refused. They're protected with DataProtection, so any replica sharing the key ring verifies them; redeemed tokens are recorded in Redis when a Redis connection is configured (so a token can't run once per replica) and in process otherwise. `confirm=false` returns a dry run of any write without executing it.

**Audit.** Besides the `tool_audit` line, every raw API write logs `api_write op=… tier=… record=… outcome=…` with outcome `ok`, `failed:<status>`, `confirmation_pending`, `dry_run` or `rejected` (with a reason), and refused reads log `api_read … outcome=rejected`. Bodies are never logged.

**Cache.** A write through `halopsa_api_invoke` evicts its own resource's cached reads and those of the resources it depends on (see [Caching](../README.md#caching)), and logs `api_write_cache op=… scope=… resources=…` with scope `resource` or `global`. Only when its resource can't be determined does it evict every `entity`, `list` and `sql` entry for the tenant plus the caller's cached reads.

---

## MCP prompts

Any MCP client (Claude, GitHub Copilot / VS Code, Microsoft 365 Copilot, ChatGPT) can invoke the server's built-in MCP prompts, automatically filtered to the enabled toolsets:

| Prompt | Required toolsets | Arguments | Purpose |
|--------|-------------------|-----------|---------|
| `triage_ticket` | `tickets` | `ticket_id`, optional `instructions` | Reads the ticket, actions and lookups; applies HaloPSA category rules and untrusted-data framing; proposes changes before writing |
| `triage_inbox` | `events` | optional `type`, `limit` | Walks through open webhook inbox events: list, claim, inspect via `read_with`, recommend triage changes, and complete |
| `draft_reply` | `tickets` _(uses `kb` if on)_ | `ticket_id`, optional `tone` | Drafts a customer-ready reply and internal troubleshooting note (citing KB articles when enabled) without sending email |
| `handoff_summary` | `tickets` | `ticket_id` | Produces a concise shift-handoff / escalation summary (impact, timeline, blockers, next action) |
| `my_queue` | `tickets`, `time` | optional `date` | Summarizes the signed-in agent's open tickets, priority hotspots, appointments and timesheet status |
| `client_health_check` | `crm`, `reporting` | `client_id` | Reviews client details, contracts, contract utilisation and open ticket patterns to surface overages or recurring issues |
| `draft_kb_article` | `tickets`, `kb` | `ticket_id` | Turns a resolved ticket into a sanitized KB article draft with customer PII and secrets stripped |

---

## MCP resources, templates, completions, subscriptions, progress and elicitation

Beyond tools and prompts, the server exposes standard MCP capabilities gated by `MCP_TOOLSETS`:

- **Resources & templates (`resources/list`, `resources/templates/list`, `resources/read`):**
  - `halopsa://schema/reference` and `halopsa://schema/erd/{domain}` (`reporting`)
  - `halopsa://events/inbox` (`events`)
  - `halopsa://lookups/{kind}` and `halopsa://tickets/{id}` (`tickets`)
  - `halopsa://clients/{id}` (`crm`)
  - `halopsa://assets/{id}` (`assets`)
  - `halopsa://kb/{id}` (`kb`)
  All entity responses are secret-redacted and size-capped.
- **Argument completions (`completion/complete`):** autocomplete for `halopsa://lookups/{kind}`, `halopsa://schema/erd/{domain}`, `triage_inbox.type`, and `draft_reply.tone`.
- **Resource subscriptions (`resources/subscribe`):** stateful sessions subscribed to `halopsa://events/inbox` or `halopsa://tickets/{id}` / `clients/{id}` / `assets/{id}` receive `notifications/resources/updated` whenever HaloPSA webhooks update them. A session can hold 100 subscriptions.
- **Progress & form elicitation:** multi-step tools (`halopsa_whoami probe_permissions=true`, `halopsa_get_contract_utilisation`, `halopsa_query`, `halopsa_run_report`) emit `notifications/progress` when a `progressToken` is supplied. When a client advertises `elicitation.form`, `halopsa_api_invoke` confirmations, `halopsa_setup_cache_webhook`, `halopsa_delete_appointment` and `halopsa_delete_timesheet_event` always ask the user through a native confirmation prompt, whatever `confirm` the model sends; clients without elicitation fall back to dry-run tokens and previews, unless `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true` refuses them.

---

## MCP protocol and limits

The server uses the official C# SDK (`ModelContextProtocol` 2.5.0) and serves two eras of MCP clients on the same endpoint:

| Client | How it connects | Sessions |
|--------|-----------------|----------|
| [2026-07-28](https://modelcontextprotocol.io/specification/2026-07-28/changelog) and later | No handshake: every request carries its protocol version, client info and capabilities in `_meta`, plus the `MCP-Protocol-Version`, `Mcp-Method` and `Mcp-Name` headers. `server/discover` returns the supported versions, capabilities and session instructions | None: every request is independent, whatever `MCP_HTTP_STATELESS` says |
| 2025-06-18 and 2025-11-25 | `initialize`, then `notifications/initialized` | An `Mcp-Session-Id` session, unless `MCP_HTTP_STATELESS` is on (the default with the Redis token store) |

Both need an OAuth bearer on `/mcp`; without one the server answers `401` with a `WWW-Authenticate` challenge pointing at `/.well-known/oauth-protected-resource`. A 2026-07-28 request with an unsupported version gets `400` and the supported versions, headers that don't match the body get `400` (`HeaderMismatch`), and a 2026-07-28 `GET` or `DELETE` on `/mcp` gets `405`, as the [Streamable HTTP transport](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http) requires. Results and `server/discover` identify the server as `halopsa-mcp` with the release version (`0.0.0-dev` in builds from source). The server doesn't use MCP logging, so it never sends `notifications/message`, with or without a per-request log level. The [Claude Code channel](../README.md#claude-code-channel) stays on 2025-11-25 on purpose.

**Limits.** MCP clients cap how much a tool may return and how long it may run, so the server keeps every call inside both:

- **Result size.** Every tool result's text, notices such as the cache line included, stays under 150,000 characters, and trimmed JSON is still valid JSON. A JSON object keeps whole records of its largest list and gets a `truncated` field (`Showing 87 of 500 records …`); a top-level JSON array, alone or after a heading line such as `Query returned 500 rows:`, keeps its first items and is followed by a `[truncated: showing 120 of 500 items …]` line; when one record is still too big, long text values are cut to 2,000 characters. Other text is cut with a `[truncated: …]` note. Ask for a smaller page or narrower filters when you see one.
- **Call time.** A tool call still running after `MCP_TOOL_TIMEOUT_SECONDS` (default 200, at most 230) is stopped with "HaloPSA didn't answer within N s", before clients give up at about 240 seconds. Each HaloPSA request, attachment download included, has its own 60-second timeout with the same kind of message; `halopsa_query` gives up after 30 seconds.
