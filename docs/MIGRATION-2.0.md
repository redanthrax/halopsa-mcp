# Migrating from 1.x to 2.0

2.0 reworks the tool surface, makes ticket writes follow how HaloPSA really behaves, and adds a raw API catalog with a write policy, a read cache, a webhook receiver with an event inbox, an optional workflow worker and an optional Claude Code channel. Most deployments upgrade by changing the image tag, but prompts, scheduled tasks, scripts and `MCP_ENABLED_TOOLS` lists that name tools or parameters need updating first.

Read this with the [release notes](https://github.com/Sumerian-Software/halopsa-mcp/releases) and the [README](../README.md). The checklist at the end is the short version.

- [Tools removed, merged or renamed](#tools-removed-merged-or-renamed)
- [Parameter changes](#parameter-changes)
- [Result shape changes](#result-shape-changes)
- [Behaviour changes](#behaviour-changes)
- [Changed defaults](#changed-defaults)
- [New configuration](#new-configuration)
- [Helm chart](#helm-chart)
- [Cache and rolling deploys](#cache-and-rolling-deploys)
- [MCP clients](#mcp-clients)
- [Upgrade checklist](#upgrade-checklist)

## Tools removed, merged or renamed

There are no aliases: a call to a removed name fails, and a removed name in `MCP_ENABLED_TOOLS` stops the server at startup.

| 1.x tool | 2.0 replacement |
|----------|-----------------|
| `halopsa_get_login_url` | `halopsa_auth_status` (its `login_url`) |
| `halopsa_capabilities` | `halopsa_whoami` with `probe_permissions=true` |
| `halopsa_get_outcomes` | `halopsa_list_lookups` with `kind=outcome`; `halopsa_get_outcome` for one outcome's fields |
| `halopsa_list_statuses` | `halopsa_list_lookups` with `kind=status` |
| `halopsa_list_request_types` | `halopsa_list_lookups` with `kind=ticket_type`; `halopsa_get_ticket_type` for one type's form |
| `halopsa_db_domains` | `halopsa_db_catalog` with no arguments |
| `halopsa_db_tables` | `halopsa_db_catalog` with `domain` and/or `search` |
| `halopsa_db_columns` | `halopsa_db_catalog` with `table` (and `column_search`) |
| `halopsa_db_search` | `halopsa_db_catalog` with `search` |
| `halopsa_db_erd` | `halopsa_db_reference` with `domain` |
| `halopsa_api_call` | `halopsa_api_get` for GETs, `halopsa_api_invoke` for POST and DELETE. PUT is gone: HaloPSA's API has none, updates are POSTs with the record's `id` |

`halopsa_list_projects` and `halopsa_list_opportunities` still exist but moved to the opt-in `sales` toolset, so they're off unless you enable it (see [Changed defaults](#changed-defaults)).

New tools are listed in the README's [tool tables](../README.md#tools-and-toolsets).

## Parameter changes

**Every parameter is snake_case.** For example `ticketId` is now `ticket_id`, `clientId` is `client_id`, `outcomeId` is `outcome_id`, `timeTaken` is `time_taken`, `startDate` is `start_date`, `utcOffset` is `utc_offset`, `submitApproval` is `submit_approval`. Optional ids are omitted rather than passed as `0`: in 1.x, `clientId=0` meant "no client"; in 2.0, leave `client_id` out.

Renamed or changed beyond snake_case:

| Tool | 1.x | 2.0 |
|------|-----|-----|
| `halopsa_list_tickets` | `count` (1-50, default 10), `status` | `limit` (1-500, default 25), `status_id`; new `site_id`, `user_id`, `ticket_type_id`, `open_only` |
| `halopsa_list_clients` | `count` (1-100) | `limit` (1-500, default 25); new `include_inactive` |
| `halopsa_list_users` | `count` | `limit` (1-500, default 25); new `site_id`, `include_inactive` |
| `halopsa_list_assets` | `count` | `limit` (1-500, default 25); new `site_id`, `user_id` |
| `halopsa_list_actions` | `ticketId`, `count` (default 10) | `ticket_id`, `limit` (1-500, default 20) |
| `halopsa_list_sites` | `clientId`, `count` (1-100) | `client_id`, `limit` (1-500, default 25) |
| `halopsa_list_agents` | `count` (1-100) | `limit` (1-500, default 25) |
| `halopsa_list_contracts` | `count` (1-100) | `limit` (1-500, default 25) |
| `halopsa_list_kb_articles` | `count` (1-100) | `limit` (1-500, default 25) |
| `halopsa_list_reports` | `count` (1-100) | `limit` (1-500, default 25); new `search` |
| `halopsa_list_appointments` | `count` (1-100) | `limit` (1-500, default 25) |
| `halopsa_list_projects` | `count` (1-100) | `limit` (1-500, default 25) |
| `halopsa_list_opportunities` | `count` (1-100) | `limit` (1-500, default 25) |
| `halopsa_add_action` | `newStatus`, `hiddenFromUser`, `outcomeId`, `ticketId`, `timeTaken` | `new_status_id`, `hidden_from_user`, `outcome_id`, `ticket_id`, `time_taken`; new `send_email`, `email_to`, `attachments`, `category_1`..`category_4`, `fields` |
| `halopsa_update_ticket` | `statusId`; `summary` required | no status parameter (use `halopsa_add_action`, below); `summary` optional; new `team`, `category_1`..`category_4`, `impact`, `urgency` |
| `halopsa_create_ticket` | `category`, `impact=0` for none | `category_1`; omit `impact` for none; new `user_id`, `team`, `category_2`..`category_4`, `urgency`, `custom_fields`, `attachments`, `send_email` |
| `halopsa_run_report` | `parameters` (a JSON object posted to `/Report/run`, which HaloPSA doesn't serve) | `start_date`, `end_date` (the reporting period), `reporting_period`, `client_id`, `limit` (1-500, default 100); runs `GET /Report/{id}?loadreport=true` |
| `halopsa_list_surveys` | `count` (1-100); read `/CustomerSatisfaction`, which HaloPSA doesn't serve | `limit` (1-500, default 25); reads `/Feedback` |
| `halopsa_get_timesheet` | `id` required | `id` optional: pass `id`, or `agent_id` and `date` |
| `halopsa_whoami` | no arguments | `probe_permissions=true` runs the endpoint probes `halopsa_capabilities` ran |
| `halopsa_db_reference` | no arguments | `domain` returns that domain's ERD |

No list tool takes `count` any more, and there is no alias: a call with `count` fails. Every list takes `limit`.

## Result shape changes

- **Lists.** Every list tool (tickets, clients, users, assets, actions, sites, agents, contracts, KB articles, reports, appointments, projects, opportunities, and the new attachment, invoice, item and quote lists) returns an object instead of HaloPSA's raw response: `count`, `more_available`, a `hint` when more rows match, and the rows under a named key (`tickets`, `clients`, `users`, `assets`, `actions`, `sites`, `agents`, `contracts`, `articles`, `reports`, `appointments`, `projects`, `opportunities`, ...). `halopsa_list_actions` no longer appends a size warning. Rows that didn't match a filter HaloPSA ignored are dropped and counted in `dropped_by_recheck`. Lists page through HaloPSA (`pageinate=true`, at most 100 per page) up to `limit`.
- **Excerpts of long text in lists.** `halopsa_list_tickets` and `halopsa_list_opportunities` return `details` as a plain-text excerpt (HTML removed, whitespace collapsed, at most 240 characters, ending in `…` when cut), and the result gets an `excerpt_note` when anything was cut, e.g. `"excerpt_note": "details cut to 240 characters (ending in …); halopsa_get_ticket returns the full text."`. `halopsa_list_kb_articles` does the same for `description`, `resolution` and `notes` (`halopsa_get_kb_article` has the full text), and `halopsa_list_reports` for `sql` (`halopsa_get_report_definition`). `halopsa_list_actions` keeps whole notes. Read the full text with the get tool for the record.
- **Reports and feedback.** `halopsa_run_report` returns `report_id`, `name`, `count`, `more_available` and `rows` (the report's rows, never its HTML table); a report HaloPSA can't load is an error with HaloPSA's reason. `halopsa_list_surveys` returns `count`, `more_available` and `feedback`, newest first.
- **Secrets are masked.** Typed results mask secret-like fields (`password`, `token`, `secret`, API keys and similar) as `[redacted]`, as the raw API tools do.
- **Size.** Every result's text, notices included, stays under 150,000 characters, and trimmed JSON stays valid: an object keeps whole records and gets a `truncated` field; a top-level array (also after a heading line such as `Query returned N rows:`) keeps its first items and is followed by a `[truncated: showing N of M items …]` line; other text is cut with a `[truncated: …]` note.
- **Cache notice.** A result served from the read cache ends with a `[cache] Served from cache: cached_at=… (age …s)` line.
- **Signed-in user.** `halopsa_get_user` without `id` returns a compact identity instead of the full record: `{"identity":"agent","id":5,"name":"Ann Agent","email":"ann@example.com","team":"Service Desk","job_title":"Engineer","permissions":{"granted_count":2,"total_claims":3,"granted":["assets_view","tickets_edit"]},"hint":"…"}` (end users get `client` instead of `team`). Pass `include_claims=true` for HaloPSA's raw `claims` list.
- **Write results.** `halopsa_add_action` reports `status.applied` after reading the ticket back; `halopsa_update_ticket` lists fields HaloPSA didn't apply in `not_applied`; `halopsa_create_ticket` lists fields the saved ticket doesn't match.

## Behaviour changes

Ticket writes follow HaloPSA's real behaviour instead of hoping for the defaults:

- **No email unless asked.** `halopsa_add_action` always sends `sendemail`: `false` unless `send_email=true` or `email_to` is given. In 1.x, `hiddenFromUser` alone didn't stop an outcome's email. `halopsa_create_ticket` sends `sendack:false` unless `send_email=true`.
- **Status is always explicit.** `halopsa_add_action` always sends `new_status`: the ticket's current status unless `new_status_id` is given. An outcome's default status no longer applies silently, and a note on a closed ticket keeps it closed. To close or reopen, use the closing or reopening outcome with `new_status_id`.
- **`halopsa_update_ticket` no longer changes status** and sends only the fields you pass. Prompts that closed tickets with `statusId` must use `halopsa_add_action`.
- **Tenant rules run.** `dont_do_rules` is no longer sent, so the tenant's rules apply to every write. `halopsa_add_action` refuses send flags and `dont_do_rules` in `fields`.
- **Read-back.** Status changes, ticket updates and new tickets are read back and the result says what HaloPSA kept, because HaloPSA's workflow can silently keep the old status.
- **Argument errors name the parameter.** A missing required argument or one of the wrong JSON type returns `Invalid request: <parameter> is required.` or `… must be an integer.` instead of a generic "An error occurred invoking" error.
- **HaloPSA's 4xx reasons are shown.** Errors include HaloPSA's message, such as `POST /api/Actions failed (400): Resolution Category is mandatory`, cleaned, with secret-like values masked and cut to 300 characters. A 403 without a message says the HaloPSA account isn't allowed to do it (the agent's role or the API application's permissions). 5xx bodies, HTML and stack traces are never shown.
- **SQL errors are errors.** `halopsa_query` used to report SQL that HaloPSA rejected as "Query returned 0 rows". It now returns a HaloPSA error with HaloPSA's message, a column suggestion for an invalid column name and a hint that `ORDER BY` needs `TOP N`.
- **Read-only mode covers more.** `HALOPSA_READ_ONLY=true` also refuses the typed write tools and applying `halopsa_setup_cache_webhook`, as well as raw API writes.
- **Raw API writes have a policy.** `halopsa_api_invoke` checks bodies against the catalog and puts side-effect operations and writes that set a send flag behind a two-step confirmation; admin operations and DELETEs are off by default; `/Application` and credential endpoints are blocked. See the README's [write policy](../README.md#raw-api-catalog-and-the-write-policy). 1.x's path guard, SQL guard and `/api/Report` write refusal carry over.
- **Attachment downloads have inline limits.** Images over `HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES` (1 MB) and other binary files over `HALOPSA_ATTACHMENT_INLINE_BYTES` (100 KB) return name, type and size instead of the content.
- **Time limit.** A tool call still running after `MCP_TOOL_TIMEOUT_SECONDS` (default 200) is stopped with "HaloPSA didn't answer within N s".

## Changed defaults

| Setting | 1.x | 2.0 |
|---------|-----|-----|
| Tools offered | every tool | toolsets `core,api,tickets,crm,assets,time,kb,reporting` (`MCP_TOOLSETS`) |
| Projects and opportunities | on | opt-in `sales` toolset (`MCP_TOOLSETS=default,sales`) |
| Invoices, items, quotes | (didn't exist) | opt-in `billing` toolset; quotes are in `sales` too |
| `events` toolset | (didn't exist) | on when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode |
| `workflow` toolset and worker | (didn't exist) | on when `HALOPSA_WORKFLOW_ENABLED=true` in HTTP mode |
| Read cache | none | `HALOPSA_CACHE=memory` with only the `reference` tier (statuses, outcomes, ticket types, agents, sites and other lookups, 15 minutes) |
| API operation catalog | none | built in the background from the instance's OpenAPI spec (`HALOPSA_API_CATALOG=on`) |
| Unknown names in `MCP_ENABLED_TOOLS` | ignored | stop the server at startup |

**The workflow worker needs an explicit opt-in.** It runs only with `HALOPSA_WORKFLOW_ENABLED=true`; an `ANTHROPIC_API_KEY` already in the environment for another reason doesn't start it (the server logs one line saying so).

## New configuration

Nothing new is required. A 1.x configuration starts 2.0 unchanged, except for `MCP_ENABLED_TOOLS` lists with removed names.

New optional settings, all described in the README's [configuration reference](../README.md#configuration-reference):

| Area | Settings |
|------|----------|
| Toolsets | `MCP_TOOLSETS` |
| Tool call time limit | `MCP_TOOL_TIMEOUT_SECONDS` |
| Write policy | `HALOPSA_READ_ONLY`, `HALOPSA_API_MAX_TIER`, `HALOPSA_API_ALLOW_ADMIN`, `HALOPSA_API_ALLOW_DELETE`, `HALOPSA_API_ALLOW`, `HALOPSA_API_DENY` |
| API catalog | `HALOPSA_API_CATALOG`, `HALOPSA_SPEC_FILE` |
| Read cache | `HALOPSA_CACHE`, `HALOPSA_CACHE_TIERS`, `HALOPSA_CACHE_<TIER>_TTL_SECONDS`, `HALOPSA_CACHE_MAX_ENTRY_BYTES`, `HALOPSA_CACHE_MEMORY_LIMIT_MB`, `HALOPSA_CACHE_WEBHOOK_TTL_SECONDS` |
| Webhook receiver | `HALOPSA_WEBHOOK_SECRET` (or `_FILE`), `HALOPSA_WEBHOOK_USERNAME` |
| Event inbox | `HALOPSA_EVENTS_RETENTION_HOURS`, `HALOPSA_EVENTS_MAX`, `HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES` |
| Attachments | `HALOPSA_ATTACHMENT_HOSTS`, `HALOPSA_ATTACHMENT_MAX_BYTES`, `HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES`, `HALOPSA_ATTACHMENT_INLINE_BYTES` |
| Workflow worker | `HALOPSA_WORKFLOW_ENABLED`, `ANTHROPIC_API_KEY` (or `_FILE`), `HALOPSA_WORKFLOW_*` |
| Claude Code channel (local process) | `HALOPSA_CHANNEL_*` |

Things to know when you turn them on:

- **Redis.** `HALOPSA_REDIS_CONNECTION` is now also used when `HALOPSA_CACHE=redis`, even with the file token store. With a Redis connection, the event inbox, workflow proposals, raw API confirmation tokens and the built API catalog are shared through Redis too.
- **DataProtection.** Redis cache entries and confirmation tokens are encrypted with DataProtection, so replicas must share the key ring, as the Redis token store already requires.
- **Storage.** Without Redis, the built API catalog is cached in an `api-catalog` folder next to the token store, so that directory must be writable (it is on the default volume).
- **Egress.** The catalog fetches `{HALOPSA_URL}/api/swagger/v2/swagger.json` (about 5 MB) at startup and every 24 hours; `HALOPSA_API_CATALOG=off` stops it. The workflow worker calls the Anthropic API.
- **Webhook.** The receiver needs `POST /webhooks/halopsa` reachable from HaloPSA, and `admin:webhooks` on the API application if you let `halopsa_setup_cache_webhook` create it.

## Helm chart

No values were removed or renamed. New values:

| Values | Purpose |
|--------|---------|
| `halopsa.cache.*` (`mode`, `tiers`, `ttlSeconds.*`, `maxEntryBytes`, `memoryLimitMb`, `webhookTtlSeconds`) | Read cache |
| `halopsa.webhook.secret`, `halopsa.webhook.username` | Webhook receiver; the secret is stored in the chart's Secret |
| `halopsa.events.*` (`retentionHours`, `max`, `claimTimeoutMinutes`) | Event inbox |
| `halopsa.workflow.*` | Workflow worker (`enabled` sets `HALOPSA_WORKFLOW_ENABLED`), with its rules in a ConfigMap (or `existingRulesConfigMap`) and its secrets in the chart's Secret (or `existingSecret`) |
| `halopsa.toolsets`, `halopsa.enabledTools` | `MCP_TOOLSETS`, `MCP_ENABLED_TOOLS` |
| `halopsa.readOnly`, `halopsa.api.*` (`maxTier`, `allowAdmin`, `allowDelete`, `allow`, `deny`) | The write policy switches |
| `mcp.toolTimeoutSeconds` | `MCP_TOOL_TIMEOUT_SECONDS` |
| `extraEnv`, `extraEnvFrom` | Any other setting, rendered verbatim into the container |

Changed behaviour: with `halopsa.cache.mode=redis` the chart passes the Redis connection and the NetworkPolicy allows Redis egress even when `halopsa.tokenStore.backend` is `file`.

The new values are only rendered when set, so an upgrade with your existing values file renders the same environment as before plus the cache and inbox defaults.

## Cache and rolling deploys

1.x has no read cache, so a mixed rollout needs care:

- **Old and new replicas don't evict each other's entries until every replica runs 2.0.** A write handled by a 1.x replica evicts nothing, so a 2.0 replica can serve a cached read that predates it. The entry's TTL bounds how stale it can be: 15 minutes for reference data with the defaults, and the `entity` (60 s), `list` (30 s) and `sql` (60 s) tiers are off unless you turn them on. If that matters, finish the rollout before enabling more tiers or the webhook receiver, or call `halopsa_clear_cache` (it clears the caller's entries on one replica in `memory` mode, everywhere in `redis` mode).
- **Webhook deliveries need 2.0.** A 1.x replica answers `POST /webhooks/halopsa` with 404 and HaloPSA retries. Point the webhook at the server only after the rollout, or accept retries during it.
- **Memory mode is per replica.** With more than one replica, use `HALOPSA_CACHE=redis` before enabling the `entity`, `list` or `sql` tiers, so a write on one replica evicts everywhere.
- **Cache tags.** Typed tools, `halopsa_api_get` and webhooks share resource tags (`c:<resource>` for a collection, `e:<resource>:<id>` for one record), and `halopsa_api_invoke` writes evict only their own resource and a small dependency map instead of the whole cache. See the README's [Caching](../README.md#caching) section.

## MCP clients

- Clients on MCP revision 2026-07-28 (`server/discover`, no sessions) and clients that use the `initialize` handshake (2025-06-18, 2025-11-25) are both served on `/mcp`; nothing to change.
- Clients that cache the tool list should refresh it after the upgrade: names, parameters and annotations changed.
- Saved prompts, scheduled tasks and agent instructions that name removed tools, camelCase parameters, `count` on any list tool, or `halopsa_update_ticket` with a status need updating.

## Upgrade checklist

1. Search prompts, scheduled tasks, scripts and agent instructions for the removed tool names, camelCase parameters, `statusId` on `halopsa_update_ticket` and `count` on any list tool (it is `limit` everywhere), and update them using the tables above.
2. Check `MCP_ENABLED_TOOLS`: remove or replace removed names, and make sure every listed tool's toolset is enabled (`MCP_TOOLSETS`), or the server won't start.
3. If you use projects or opportunities, set `MCP_TOOLSETS=default,sales`; add `billing` for invoices, items and quotes.
4. To run the workflow worker, set `HALOPSA_WORKFLOW_ENABLED=true` (Helm `halopsa.workflow.enabled`) with its settings; otherwise there's nothing to do.
5. Decide on the write policy: `HALOPSA_READ_ONLY=true` for read-only connectors; otherwise review `HALOPSA_API_MAX_TIER`, `HALOPSA_API_ALLOW_ADMIN` and `HALOPSA_API_ALLOW_DELETE` (off by default).
6. Decide on caching: the default caches reference data in process for 15 minutes. Use `HALOPSA_CACHE=off` to keep 1.x behaviour, or `HALOPSA_CACHE=redis` with more than one replica before adding tiers.
7. Allow egress to the HaloPSA host for the OpenAPI spec (already allowed for API calls), or set `HALOPSA_API_CATALOG=off` if you don't use the raw API tools.
8. Helm: review the new `halopsa.cache.*`, `halopsa.webhook.*`, `halopsa.events.*`, `halopsa.workflow.*`, `halopsa.toolsets`, `halopsa.readOnly`, `halopsa.api.*` and `mcp.toolTimeoutSeconds` values, and put anything else in `extraEnv`.
9. Roll out. Expect cached reads on 2.0 replicas not to be evicted by writes on 1.x replicas until the rollout finishes; TTLs bound it.
10. Optional, after every replica runs 2.0: set `HALOPSA_WEBHOOK_SECRET`, call `halopsa_setup_cache_webhook` to create the webhook, and use the event inbox, workflow worker or Claude Code channel.
11. Check the deployment: `/ready` returns 200, `halopsa_auth_status` works for a signed-in user, `tools/list` shows the tools you expect, and with `MCP_READY_VERBOSE=1` the API catalog shows `loaded`.
