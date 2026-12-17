# Changelog

All notable changes to this project are documented here. Version numbers match [GitHub Releases](https://github.com/redanthrax/halopsa-mcp/releases) and Docker Hub semver tags (`redanthrax/halopsa-mcp:<version>`).

## [2.3.0] - 2026-12-17

### Added
- **Risk metadata on every tool result:** each `tools/call` result, including errors and refused calls, now carries `_meta["halopsa/risk"]` with `tier` (`read`, `read-sensitive`, `write`, `side-effect`, `admin`, `destructive`), `read_only` and `destructive` (the tool's annotations), `changes` (`halopsa`, `server` for this server's own state, or `external`) on anything that is not a read, and `preview: true` when the call only previewed its change (`halopsa_setup_cache_webhook` without `confirm`, `halopsa_trigger_fire` and `halopsa_playbooks_learn` dry runs, `halopsa_api_invoke` dry runs). Each tool's tier is set explicitly: `halopsa_query` is `read-sensitive`, `halopsa_setup_cache_webhook` is `admin`, `halopsa_trigger_fire` is `side-effect`, and HaloPSA writes become `side-effect` when `send_email` or `email_to` asks HaloPSA to send email; `halopsa_api_get` and `halopsa_api_invoke` report the tier of the operation they ran or previewed.

### Changed
- **Dependencies:** Anthropic 13.22.0, StackExchange.Redis 3.5.15 and WolverineFx 7.2.0 (Wolverine handler code regenerated); updated .NET SDK build image.

### Security
- **Runtime image:** the Alpine runtime stage is rebuilt without the build cache, so `apk upgrade` always applies current security fixes; this picks up busybox 1.37.0-r35 (CVE-2026-38754).
- **arm64 image:** Alpine has not yet published the busybox fix for aarch64, so the arm64 image still ships 1.37.0-r32. The image scan ignores CVE-2026-38754 until 2027-01-17 (`.trivyignore`); the server never runs a shell.

## [2.2.5] - 2026-12-15

### Fixed
- **Ticket Playbooks backfill dry-run accuracy:** `halopsa_playbooks_learn` (`dry_run=true`) now batch-queries `halopsa_pattern_observations` via `IPatternStore.GetObservedTicketIdsAsync` and evaluates both configured kind conditions and ad-hoc backfill filters, accurately reporting `already_observed`, `filtered_out` (with reason), and `would_analyze` alongside each ticket's `ticket_type_id`, `category_1`, and `team` instead of reporting `already_observed: 0` for all rows.

### Added
- **Exclusion conditions for Ticket Playbooks and Triggers:** `TriggerConditions` (used by `playbooks.json` and `triggers.json`) now supports `exclude_ticket_type_ids`, `exclude_teams`, `exclude_client_ids`, `exclude_status_ids`, `exclude_priority_ids`, `exclude_categories`, and `exclude_summary_contains` so live auto-learning on `Closed`, live matching on `New Ticket Logged`, and triggers skip automated alerts, digests, or billing noise without spending model tokens.
- **Ad-hoc backfill filters on `halopsa_playbooks_learn`:** Added optional `ticket_type_ids`, `exclude_ticket_type_ids`, `exclude_teams`, `exclude_categories`, and `exclude_summary_contains` comma-separated parameters (applied to both `dry_run=true` previews and `dry_run=false` runs).

## [2.2.4] - 2026-12-15

### Fixed
- **Ticket Playbooks multi-token precision & lexical-first ranking:** Candidate search in `PostgresPatternStore` and `MemoryPatternStore` now requires at least 2 distinct identity-field token hits on multi-word queries (3 on long 8+ token notes) and weights lexical token hits + title/tag matches well above generic metadata (`category_1`, `ticket_type_id`, `team`), eliminating single-word false positives (e.g. `"Windows 11 release"` matching `"quarantine release review"`, or `"portal"` onboarding playbooks matching `"Terminate user: Portal Test"`).
- **`halopsa_add_action` Charge Rate (`fields.chargerate` / `fields.actioncode`) & `notehtml`:** `OutcomeFields.Parameter` now maps HaloPSA's legacy DB field names `actioncode` → `fields.chargerate` and `notehtml` → `note`, and `ActionFieldInput.Parse` transparently translates `fields.actioncode` to `chargerate` when the tenant's `Actions` OpenAPI schema exposes `chargerate` instead of `actioncode`.

## [2.2.3] - 2026-12-14

### Fixed
- **Ticket Playbooks candidate relevance & zero-leakage filtering:** `SearchCandidatesAsync` (PostgreSQL and in-memory) now enforces a real lexical/tag match (or `category_1` fallback when no text tokens are present) in `WHERE` when `RequireRelevance` is enabled, so unrelated playbooks are never returned on `_playbooks` hints, `halopsa_playbook_match`, or incoming `New Ticket Logged` matching.
- **OR full-text search for real ticket summaries:** Tokenizes meaningful ASCII words (stripping HTML tags and filler stopwords) into a safe PostgreSQL `to_tsquery('english', 'tok1 | tok2 | ...')` ranked by `ts_rank_cd` plus tag boosts, so ticket summaries containing customer/sender text match PII-stripped playbooks reliably.
- **Client-scoped playbooks on free-text `halopsa_playbook_match`:** Added optional `client_id` parameter to `halopsa_playbook_match`; free-text queries without `ticket_id` or `client_id` now search across both tenant-wide and client-scoped playbooks while ticket and explicit `client_id` lookups preserve strict client isolation.

## [2.2.2] - 2026-12-14

### Added
- **Zero-config custom Ticket Playbook kinds:** `PatternWorker` now automatically matches ready/pinned playbooks of any custom kind stored in PostgreSQL on `New Ticket Logged` without requiring a `playbooks.json` edit (while still respecting kinds explicitly set to `"enabled": false`).
- `halopsa_playbook_upsert` now returns `auto_match_active` (and a `warning` listing enabled kinds whenever saved into an explicitly disabled kind), and `halopsa_playbook_match` / fast `_playbooks` hints include stored custom kinds alongside configured enabled kinds.

### Changed
- `McpSessionInstructions` now directs assistants to call `halopsa_playbook_upsert` directly once a user confirms creating a Ticket Playbook (using `status="pinned"` for immediate activation) instead of handing users raw JSON configuration files.

## [2.2.1] - 2026-12-14

### Changed
- Strengthened proactive **Ticket Playbooks** capture detection:
  - `McpSessionInstructions` now explicitly guides connected LLMs to offer saving a HaloPSA Ticket Playbook during ticket QA / missed-runbook reviews and multi-connector investigations — even when an external runbook or skill already exists — and to surface that offer at wrap-up whenever `_playbooks.matched_count == 0`.
  - `halopsa_list_actions` and `halopsa_add_action` now also attach fast, zero-LLM-token PostgreSQL `_playbooks` match/capture hints (alongside `halopsa_get_ticket`) when Ticket Playbooks is enabled, fail-open and omitted when disabled.

## [2.2.0] - 2026-12-14

### Added
- **Ticket Playbooks (PostgreSQL + AI, open-ended workflows)** (`HALOPSA_PLAYBOOKS_ENABLED=true`, `HALOPSA_POSTGRES_CONNECTION`, optional `HALOPSA_PLAYBOOKS_CONFIG_FILE`): uses the connected multi-provider AI API to categorize recurring tickets/tasks/solutions into customizable playbook kinds (built-in `solution` kind by default, plus MSP-defined `procedure`, `investigation`, `dispatch`, `scheduling`, or any custom kind in [docs/playbooks.example.json](docs/playbooks.example.json)), persists playbooks and match counts atomically in PostgreSQL (`Npgsql`, `tsvector` + GIN full-text search, observation & application dedupe tables), learns automatically from `Closed` ticket webhooks and on-demand backfill, and automatically applies each playbook's configured action (`private_note` — e.g. HTML-encoded "Likely Solution" or process guidance note, `proposal`, `trigger` with `"on_demand": true` trigger routes, or `suggest_only`) once `match_count >= min_count` (default `3`) or when pinned; adds the `playbooks` MCP toolset (`halopsa_playbooks_list`, `halopsa_playbook_get`, `halopsa_playbook_upsert`, `halopsa_playbook_delete`, `halopsa_playbook_match`, `halopsa_playbooks_learn`), `halopsa://playbooks/catalog` resource, `capture_playbook` MCP prompt, proactive session instructions & fast PostgreSQL `_playbooks` hints on `halopsa_get_ticket`, `/metrics` counters, and Helm chart values (`halopsa.postgres.*`, `halopsa.playbooks.*`)
- **OAuth 2.1 `client_credentials` grant on `/token`** (`MCP_CLIENT_CREDENTIALS_ENABLED=true`, `MCP_SERVICE_CLIENT_ID`, `MCP_SERVICE_CLIENT_SECRET`, `HALOPSA_SERVICE_CLIENT_ID`/`SECRET`, `HALOPSA_SERVICE_SCOPES`) supporting `client_secret_basic` and `client_secret_post` with RFC 8707 resource validation so headless external skill runners obtain short-lived opaque `mcp_...` tokens while HaloPSA credentials stay server-side; advertised in `/.well-known/oauth-authorization-server` when enabled
- **Open event & 5-field cron trigger router** (`HALOPSA_TRIGGERS_FILE`) emitting ID-only signed **CloudEvents 1.0** webhooks (`X-HaloPsaMcp-Timestamp`, `X-HaloPsaMcp-Signature: v1=<hmac-sha256>`, optional `Authorization` header, bounded retries on 408/429/5xx/network, Redis/in-memory atomic deduplication across replicas, per-trigger IANA time zones, `"on_demand": true` triggers for playbook/manual firing, and fresh ticket condition matching); adds the `triggers` toolset (`halopsa_triggers_list`, `halopsa_trigger_fire` with `dry_run=true` default), `halopsa://triggers/routes` MCP resource, and Prometheus trigger counters on `/metrics`
- **Standalone proposal engine & open proposal submission**: set `HALOPSA_PROPOSALS_ENABLED=true` to run the human-in-the-loop proposal store and approval workflow without an LLM API key or built-in rules file; adds `halopsa_workflow_proposal_create` (validating categories and teams against HaloPSA reference lists and posting a private non-emailing `WF-XXXXXX` approval note with `event_id` idempotency)
- **Documentation & interop guides**: reorganized `README.md` around hero capabilities, split out the complete MCP surface into `docs/MCP-SURFACE.md`, added a Local / Docker / Kubernetes deployment guide in `docs/SETUP.md`, and added `docs/INTEROP-SPEC.md`, `docs/triggers.example.json`, `docs/playbooks.example.json`, and Helm chart values for `halopsa.clientCredentials.*`, `halopsa.proposals.*`, `halopsa.triggers.*`, `halopsa.postgres.*`, and `halopsa.playbooks.*`

### Fixed
- `HaloPsaMcpTools.UnwrapCollectionPayload` no longer unwraps a single HaloPSA entity object carrying an `id` and one nested array (such as `customfields`) as if it were a collection wrapper
- `PatternLearner` validates `match_existing` playbook IDs against the current playbook kind's candidates, preventing cross-kind `match_count` increments

## [2.1.0] - 2026-12-13

### Added
- Multi-provider workflow worker: set `HALOPSA_WORKFLOW_PROVIDER` (`anthropic`, `openai`, `azure-openai`, `github-models`, `gemini` or `openai-compatible`), `HALOPSA_WORKFLOW_API_KEY` (with provider-specific fallbacks `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, `GITHUB_TOKEN`, `GEMINI_API_KEY`), and optional `HALOPSA_WORKFLOW_BASE_URL` / `HALOPSA_WORKFLOW_API_VERSION`. Existing `ANTHROPIC_API_KEY` setups continue working unchanged. `HALOPSA_WORKFLOW_EFFORT` also accepts `none` (the default for non-Anthropic providers) and model ids now allow `/` and `:` for namespaced models
- Workflow worker read-only tools `list_related_tickets` (scoped to the triggering ticket's client or end user), `search_kb` and `get_kb_article` (automatically requesting `read:knowledge` only when enabled in a rule), plus `detect-duplicates-or-outage` and `escalation-summary` examples in `docs/workflow-rules.example.json`
- Workflow proposal validation now checks `changes.team` against active HaloPSA teams (`/api/Team`) with closest-match suggestions and canonical spelling normalization
- Standard MCP prompts (`triage_ticket`, `triage_inbox`, `review_proposals`, `draft_reply`, `handoff_summary`, `my_queue`, `client_health_check`, `draft_kb_article`), automatically filtered by enabled toolsets, so Claude, Copilot, ChatGPT and other MCP clients share the same workflows
- Standard MCP resources & templates (`halopsa://schema/reference`, `halopsa://schema/erd/{domain}`, `halopsa://events/inbox`, `halopsa://workflow/proposals`, `halopsa://lookups/{kind}`, `halopsa://tickets/{id}`, `halopsa://clients/{id}`, `halopsa://assets/{id}`, `halopsa://kb/{id}`), argument completions (`completion/complete`), webhook/workflow-driven resource subscriptions (`resources/subscribe` + `notifications/resources/updated`), progress notifications (`notifications/progress`), and interactive form elicitation (`elicitation/create`) with transparent dry-run fallback
- Typed PSA tools: `halopsa_link_tickets`, `halopsa_list_slas`, `halopsa_create_appointment`, `halopsa_update_appointment`, `halopsa_delete_appointment`, `halopsa_create_kb_article`, `halopsa_update_kb_article`, `halopsa_create_asset`, `halopsa_update_asset`, `halopsa_update_user`, and `halopsa_list_recurring_invoices`

### Changed
- Workflow worker optimizations: Anthropic tool definitions now set `CacheControlEphemeral` alongside the system prompt; multiple read-only tool calls in one turn execute concurrently; static reference lookups (`list_lookups`, `get_ticket_type`, `get_outcome`, category/team validation) use the `reference` read cache tier while ticket and action reads stay uncached; `MemoryWorkflowStore` prunes expired proposals, run markers and old daily counters; `WorkflowWorker` throttles expiry sweeps to once per minute

## [2.0.4] - 2026-12-11

### Security
- A webhook delivery with more than 50 items no longer goes into the event inbox: the server clears the tenant's cached reads, logs a warning and still answers 204, so HaloPSA doesn't retry it. A single authenticated request could otherwise push every real event out of the inbox

## [2.0.3] - 2026-12-09

### Fixed
- `halopsa_get_timesheet` builds the day in the organisation's time zone. It used to read HaloPSA's day in UTC, which left out entries after UTC midnight (the evening in the Americas) and didn't take breaks off the hours worked; it takes an optional `utc_offset`, and `halopsa_update_timesheet` reads the day the same way before saving it

## [2.0.2] - 2026-12-09

### Changed
- Agent-scoped tools default to the signed-in agent: `halopsa_list_appointments` lists your own appointments unless `agent_id` or the new `all_agents=true` is given, `halopsa_get_timesheet` needs only a date for your own day, and `halopsa_upsert_timesheet_event` sets your agent id on new entries instead of leaving it to HaloPSA

## [2.0.1] - 2026-12-09

### Added
- `halopsa_upsert_timesheet_event` records breaks: `break_type` (HaloPSA's break names, `halopsa_list_lookups kind=lookup lookup_id=86`) and `break_note`; a break is saved as event type 1 without a ticket

### Fixed
- `halopsa_list_timesheet_events` without `agent_id` lists the signed-in agent's own entries. It used to return every agent's entries the account could see, which for an administrator is the whole team

## [2.0.0] - 2026-12-09

2.0: a reworked tool surface with toolsets, ticket writes that follow HaloPSA's real behaviour, a raw API catalog with a write policy, a read cache, a webhook receiver with an event inbox, an optional workflow worker and an optional Claude Code channel. It has breaking changes to tool names, parameters and defaults: read the [2.0 migration guide](https://github.com/redanthrax/halopsa-mcp/blob/master/docs/MIGRATION-2.0.md) before upgrading.

### Added
- Workflow worker (optional, off unless `HALOPSA_WORKFLOW_ENABLED=true` in HTTP mode; an `ANTHROPIC_API_KEY` alone doesn't start it, and the server logs that the worker is off): runs Claude, through the official Anthropic C# SDK (`Anthropic` 13.19.0), on new ticket events from the event inbox that match a rule in `HALOPSA_WORKFLOW_RULES_FILE` (JSON: events, conditions checked against a fresh read of the ticket, operator prompt, model, effort, allowed tools, token budget, timeout; validated at startup, example in `docs/workflow-rules.example.json`). The model gets a narrow set of read-only tools and `propose_changes`; its proposal is stored (Redis when configured, otherwise in process) and posted to the ticket as a private, non-emailing note that keeps the status. A proposal is applied once, as the worker's own client-credentials API application (`HALOPSA_WORKFLOW_CLIENT_ID`, `HALOPSA_WORKFLOW_CLIENT_SECRET`; scopes `read:tickets edit:tickets read:customers read:assets`), through the write policy and never with email, when an agent replies on the ticket with a private note `approve WF-…` (optionally limited to `HALOPSA_WORKFLOW_APPROVERS`) or someone approves it from the new `workflow` toolset (`halopsa_workflow_proposals_list`, `halopsa_workflow_proposal_approve`, `halopsa_workflow_proposal_reject`), on by default when the worker runs. Proposals are bound to a content hash and expire after `HALOPSA_WORKFLOW_PROPOSAL_TTL_HOURS` (default 72). Limits: per-run token budget and timeout, `HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY` (default 100) and `HALOPSA_WORKFLOW_CONCURRENCY` (default 2). Ticket text reaches the model only as delimited untrusted data. `/metrics` counts runs, tokens and proposals; logs never hold ticket content, prompts or model output. Helm `halopsa.workflow.*`, with the rules in a ConfigMap
- With the workflow worker on, webhook deliveries are kept in the event inbox even when the `events` toolset is off
- Claude Code channel (research preview): `--channel` runs a local stdio MCP server that declares `claude/channel`, signs in to an HTTP deployment through its existing OAuth flow (loopback redirect on `HALOPSA_CHANNEL_CALLBACK_PORT`, default 3335; tokens encrypted in `HALOPSA_CHANNEL_DATA_DIR`), polls `halopsa_events_list` every `HALOPSA_CHANNEL_POLL_SECONDS` (default 15) and sends one `notifications/claude/channel` event per new inbox event, at most `HALOPSA_CHANNEL_MAX_PER_POLL` (default 10) per poll. Notifications hold event ids, record ids and the event name only, labelled as untrusted data, with `read_with` and `claim_with` hints; every value is re-validated locally. Filters: `HALOPSA_CHANNEL_RECORD_TYPES`, `HALOPSA_CHANNEL_EVENTS`, `HALOPSA_CHANNEL_AGENT_IDS`, `HALOPSA_CHANNEL_RECORD_IDS`. A cursor in the data dir prevents repeats across restarts; errors back off up to 5 minutes. One-way: no tools, no permission relay, no auto-claim, and no new server endpoint. Stays on MCP protocol 2025-11-25 so Claude Code registers it. `scripts/local-channel.sh` runs it in Docker
- Event inbox: with the webhook receiver enabled, each HaloPSA delivery is kept as an event (ids only: record type and id, a client event's related ticket ids, event name and number, agent id, timestamps; never `message` or `content`), deduped on the delivery id for 24 hours, scoped per tenant, and kept for `HALOPSA_EVENTS_RETENTION_HOURS` (default 168) up to `HALOPSA_EVENTS_MAX` (default 10000) events. New `events` toolset, on by default when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode: `halopsa_events_list` (oldest first; `since`, `type`, `status`, `limit`), `halopsa_events_claim` and `halopsa_events_complete` (optional note), with claims that expire after `HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES` (default 30). Results name the tool that reads each record and are labelled as untrusted data. Shared across replicas through Redis when a Redis connection is configured, in process otherwise. Claims change only the inbox, so they work in read-only mode. An inbox failure never fails the delivery or its cache eviction. `/metrics` counts events received, deduped, trimmed and failed appends; Helm `halopsa.events.*`
- Toolsets: `MCP_TOOLSETS` picks which groups of tools a deployment offers: `core`, `api`, `tickets`, `crm`, `assets`, `time`, `kb` and `reporting` by default, plus opt-in `sales` and `billing` (`default,billing`, or `all`). `MCP_ENABLED_TOOLS` narrows the selection further. An unknown toolset, an unknown or removed tool name, or a tool whose toolset isn't enabled stops the server at startup
- `halopsa_list_lookups`: status (with auto-close and SLA-hold settings), ticket type, outcome (with its default status and email), category lists 1-4, priority (per SLA), impact, urgency, team, or any lookup list by id, in one tool
- `halopsa_get_ticket_type`: a ticket type's agent new-ticket form, with each field's label, type, whether the form marks it mandatory (`mandatory_on_form`), which `halopsa_create_ticket` parameter sets it, choice values, expanded field groups and category restrictions
- Attachments: `halopsa_list_attachments` (rows for other tickets are dropped), `halopsa_upload_attachment` and `halopsa_download_attachment`. Downloads follow HaloPSA's short-lived link without credentials, over HTTPS on the HaloPSA host or `HALOPSA_ATTACHMENT_HOSTS` (default `*.haloservicedesk.com`), refuse redirects and stop at `HALOPSA_ATTACHMENT_MAX_BYTES` (default 10 MB); images come back as images, text as text and other files as embedded resources. `halopsa_create_ticket` and `halopsa_add_action` take `attachments` too
- `halopsa_get_user` (an end user with roles, or without `id` whoever is signed in, read from `/Agent/me` or, for an end user, `/Users/me`, which alone answers 404 for agents: a compact identity with `identity` (`agent` or `end_user`), `id`, `name`, `email`, `team` (agents), `client` (end users) and `job_title`, plus `permissions` with the sorted names of the granted claims (a claim with an empty, missing, `0` or false value isn't granted; a level above 1 is listed as `Name: N`) and their counts; `include_claims=true` adds the raw `claims` list) and `halopsa_create_user`, which refuses a duplicate email and decides the outcome by reading the client's users back, because HaloPSA can create a user while answering with an error; it never retries
- Read-only `billing` toolset (opt-in): `halopsa_list_invoices`, `halopsa_get_invoice`, `halopsa_list_items`, and `halopsa_list_quotes` / `halopsa_get_quote`, which the opt-in `sales` toolset also offers
- `halopsa_create_ticket` takes `user_id`, `team`, `category_2`..`category_4`, `urgency` and `custom_fields`; `halopsa_update_ticket` takes `team`, `category_1`..`category_4`, `impact` and `urgency`, and `summary` is optional
- Every tool carries MCP annotations (read-only, destructive, idempotent, open-world)
- `halopsa_get_outcome`: an outcome's default status and email and its action fields, with which its form marks mandatory (`mandatory_on_form`, not always enforced by HaloPSA's API) and the `halopsa_add_action` parameter for each. `halopsa_add_action` takes `category_1`..`category_4` (sent as `new_category1..4`) and `fields` for other action fields, checked against HaloPSA's Actions schema with suggestions; send flags and `dont_do_rules` are refused there. When HaloPSA refuses an action for a mandatory field, the error lists the fields the outcome marks mandatory with their parameters
- The session instructions describe the write semantics below, and say so when the server is read-only
- `halopsa_setup_cache_webhook` creates or repairs the HaloPSA webhook that evicts the read cache (preview first, `confirm=true` to apply; needs `admin:webhooks` on the API application), and `halopsa_auth_status` reports its state under `cache_webhook`, including why it can't be set up
- HaloPSA webhooks can evict cached reads: with `HALOPSA_WEBHOOK_SECRET` set, `POST /webhooks/halopsa` (Basic auth, HTTP mode) evicts the ticket named by the delivery (`content.ticket_id`, or `object_id` for ticket events), or every non-reference entry when there's none, so changes made in HaloPSA don't wait for a TTL
- HaloPSA read responses are cached (`Microsoft.Extensions.Caching.Hybrid`), in process by default and in Redis with `HALOPSA_CACHE=redis`. Tiers with their own TTLs: reference data (15 min, the only tier on by default), single records (60 s), lists and report runs (30 s) and `halopsa_query` SQL (opt-in). Entries are keyed per tenant and sign-in session, so one user's cached data is never served to another. Writes evict what they change for every user, across replicas in `redis` mode. In Redis, keys are SHA-256 hashes and values are encrypted with DataProtection. Cached results say so with `cached_at`, and the new `halopsa_clear_cache` tool fetches fresh data. `HALOPSA_CACHE=off` restores uncached reads. Settings: `HALOPSA_CACHE`, `HALOPSA_CACHE_TIERS`, `HALOPSA_CACHE_<TIER>_TTL_SECONDS`, `HALOPSA_CACHE_MAX_ENTRY_BYTES`, `HALOPSA_CACHE_MEMORY_LIMIT_MB`, and `halopsa.cache.*` in the Helm chart
- `/metrics` reports cache hits and misses per tier, evictions, oversize responses and reads that skipped the cache

- With the HaloPSA webhook enabled, reads a webhook can evict are always cached: tickets (and their actions, opportunities and projects), clients, assets, end users, sites and ticket types. In `redis` mode they live for `HALOPSA_CACHE_WEBHOOK_TTL_SECONDS` (default 900, Helm `halopsa.cache.webhookTtlSeconds`; `0` turns this off); in `memory` mode they keep their tier TTL. Contracts, KB articles, appointments, timesheets, reports, surveys, agents, statuses and outcomes have no HaloPSA change events and are cached as before
- The webhook receiver classifies each delivery by its event name, including tenant-renamed terms, and evicts only that record type: the client, asset or ticket named by `object_id` (or `content.ticket_id`) plus its list, or every cached read of a site, user or ticket type. Unclassifiable deliveries still evict every non-reference entry
- `halopsa_setup_cache_webhook` subscribes to every covered event (ticket, client, site, user, asset and ticket type changes) and adds missing ones to an existing webhook
- An operation catalog built in the background from the instance's own OpenAPI spec (`/api/swagger/v2/swagger.json`, or `HALOPSA_SPEC_FILE`), with an embedded overlay for tag aliases, missing list parameters, wrapper keys, risk tiers, a block list and off-spec endpoints. The built catalog is cached by spec hash in Redis or next to the token store for 24 hours, so restarts and replicas don't refetch. A failed fetch logs one warning and changes nothing else; `HALOPSA_API_CATALOG=off` turns it off. Its status shows in verbose `/ready`
- Four raw API tools built on the catalog: `halopsa_api_search` (ranked search with each hit's tier and policy), `halopsa_api_describe` (parameters, paging, wrapper key and trimmed body fields), `halopsa_api_get` (read-only GETs, cached by tier, `page`/`page_size` for pageinate endpoints, secret-like fields redacted) and `halopsa_api_invoke` (POST and DELETE, marked destructive). Bodies are checked against the catalog: single objects are wrapped where an array is expected, unknown properties are refused with suggestions, types are checked, and SQL in `*sql*` properties must pass the `halopsa_query` guard. Output is trimmed to about 150,000 characters with a note
- A risk-tier write policy for the raw API tools: reads, redacted sensitive reads and plain writes run; side-effect operations, and writes whose body sets a send flag such as `sendemail`, `sendack` or `emailto*`, need a two-step confirmation (a dry run with a 5-minute, single-use token bound to the request and session, then the same call with `confirm=true`); admin operations and DELETEs are off unless `HALOPSA_API_ALLOW_ADMIN` or `HALOPSA_API_ALLOW_DELETE` is `true`, then need confirmation; blocked operations, now including every `/Application` method, open only to an explicit `HALOPSA_API_ALLOW` pattern. `HALOPSA_API_MAX_TIER`, `HALOPSA_READ_ONLY`, `HALOPSA_API_ALLOW` and `HALOPSA_API_DENY` tune it; invalid values stop the server at startup. Every raw API write is logged with operation, tier, record id and outcome, never the body
- A ceiling on tool call time: a call still running after `MCP_TOOL_TIMEOUT_SECONDS` (default 200, at most 230, so it ends before MCP clients give up at about 240 s) is stopped and returns "HaloPSA didn't answer within N s". A single HaloPSA request that hits its 60-second timeout now returns the same kind of message instead of a generic error. An out-of-range value stops the server at startup
- `halopsa_download_attachment` returns images up to `HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES` (default 1 MB) and other binary files up to `HALOPSA_ATTACHMENT_INLINE_BYTES` (default 100 KB) inline; larger files return their name, type and size with a note instead of the content. Both must be at most `HALOPSA_ATTACHMENT_MAX_BYTES`, or the server stops at startup
- The Helm chart sets `MCP_TOOLSETS`, `MCP_ENABLED_TOOLS`, `HALOPSA_READ_ONLY`, the `HALOPSA_API_*` write policy and `MCP_TOOL_TIMEOUT_SECONDS` from `halopsa.toolsets`, `halopsa.enabledTools`, `halopsa.readOnly`, `halopsa.api.*` and `mcp.toolTimeoutSeconds` (each only when set), and renders `extraEnv` and `extraEnvFrom` verbatim for any other setting
- The server identifies itself to MCP clients as `halopsa-mcp` with its release version, in `server/discover`, `initialize` and results. Release images take the version from the git tag (the Dockerfile's `VERSION` build argument); builds from source report `0.0.0-dev`
- Every tool result's text is kept under 150,000 characters, the limit MCP clients accept, by one check on every call that runs after the cache notice and other suffixes are added. Trimmed JSON stays valid: objects keep whole records of their largest list with a `truncated` field, top-level arrays (also after a heading line like `Query returned N rows:`) keep their first items followed by a `[truncated: showing N of M items …]` line, and only other text is cut with a note. Before, `halopsa_query` with a large `TOP N` and text attachments up to 100,000 characters plus metadata could go over

### Removed
- **BREAKING:** Tools renamed, folded or removed, with no aliases. A removed name in `MCP_ENABLED_TOOLS` now stops the server at startup:

  | Removed | Use instead |
  |---------|-------------|
  | `halopsa_get_login_url` | `halopsa_auth_status` (`login_url`) |
  | `halopsa_capabilities` | `halopsa_whoami` with `probe_permissions=true` |
  | `halopsa_get_outcomes` | `halopsa_list_lookups` with `kind=outcome` |
  | `halopsa_list_statuses` | `halopsa_list_lookups` with `kind=status` |
  | `halopsa_list_request_types` | `halopsa_list_lookups` with `kind=ticket_type`; `halopsa_get_ticket_type` for one type's fields |
  | `halopsa_db_domains` | `halopsa_db_catalog` with no arguments |
  | `halopsa_db_tables` | `halopsa_db_catalog` with `domain` and/or `search` |
  | `halopsa_db_columns` | `halopsa_db_catalog` with `table` (and `column_search`) |
  | `halopsa_db_search` | `halopsa_db_catalog` with `search` |
  | `halopsa_db_erd` | `halopsa_db_reference` with `domain` |
  | `halopsa_update_ticket` `statusId` | `halopsa_add_action` with an outcome and `new_status_id` |
  | `halopsa_add_action` `newStatus`, `hiddenFromUser`, `outcomeId`, `ticketId`, `timeTaken` | `new_status_id`, `hidden_from_user`, `outcome_id`, `ticket_id`, `time_taken` |
  | `halopsa_list_tickets` `count`, `status` | `limit`, `status_id` |
  | `halopsa_create_ticket` `category` | `category_1` |

- **BREAKING:** `halopsa_api_call` is gone, with no alias. Use `halopsa_api_get` for reads and `halopsa_api_invoke` for writes; the old path guard, SQL guard and `/api/Report` write refusal carry over, and PUT, which HaloPSA's API doesn't have, is no longer accepted

### Changed
- Upgrading the server signs everyone out: each session records the server version that created it, and a newer version (SemVer precedence, release candidates included) retires older sessions, including those from before 2.0. The next connection is a fresh HaloPSA sign-in, which picks up any API application permissions changed since; a reconnect that only refreshes tokens keeps the old permissions
- **BREAKING:** Ticket writes follow HaloPSA's real behaviour. `halopsa_add_action` always sends `sendemail` (false unless `send_email=true` or `email_to` is given; `hiddenfromuser` never stopped an outcome's email) and always sends `new_status`: the ticket's current status unless `new_status_id` is given, so an outcome's default status no longer applies silently and a note on a closed ticket keeps it closed. `dont_do_rules` is no longer sent, so tenant rules run. Status changes are read back and reported (`status.applied`) when HaloPSA's workflow keeps the old status. `halopsa_create_ticket` sends `sendack:false` unless `send_email=true`
- **BREAKING:** `halopsa_update_ticket` no longer sets the status (close or reopen with `halopsa_add_action`, an outcome and `new_status_id`), sends only the fields you pass, and reads the ticket back to list fields HaloPSA didn't apply (`not_applied`). `halopsa_create_ticket` lists fields the saved ticket doesn't match, and a 400 points at `halopsa_get_ticket_type`
- **BREAKING:** Tool parameters are snake_case everywhere (`client_id`, `ticket_id`, `outcome_id`, `time_taken`, `start_date`, ...) and optional ids are omitted rather than passed as 0
- **BREAKING:** `halopsa_list_tickets`, `halopsa_list_clients`, `halopsa_list_users` and `halopsa_list_assets` take `limit` (up to 500) instead of `count` and page with `pageinate=true`, `page_no` and `page_size` (at most 100), stopping at the first short page. Rows that don't match a filter HaloPSA ignored are dropped and counted (`dropped_by_recheck`). `halopsa_list_assets` with `user_id` narrows by the user's name and checks each asset's users, because HaloPSA ignores `user_id` on assets. List results are an object with `count`, `more_available` and the rows
- **BREAKING:** `halopsa_run_report` runs the report with `GET /api/Report/{id}?loadreport=true` and returns its rows (`report_id`, `name`, `count`, `more_available`, `rows`; never the HTML table) instead of posting to `/api/Report/run`, which HaloPSA answers with 405. `parameters` is gone: `start_date` and `end_date` (sent as `reportingperiodstartdate` and `reportingperiodenddate`), `reporting_period`, `client_id` and `limit` (1-500, default 100) replace it. A report HaloPSA doesn't load (`report.loaded=false`) is an error with HaloPSA's `load_error`, cleaned like other HaloPSA reasons
- **BREAKING:** `halopsa_list_surveys` reads `/api/Feedback` instead of `/api/CustomerSatisfaction`, which HaloPSA answers with 404. HaloPSA's feedback list takes no filters, so `ticket_id` is applied by the server; responses come newest first under `feedback`, and `limit` (1-500, default 25) replaces `count`. The raw API catalog no longer lists the off-spec `GET /CustomerSatisfaction` and `POST /Report/run`
- **BREAKING:** `halopsa_list_actions`, `halopsa_list_sites`, `halopsa_list_agents`, `halopsa_list_contracts`, `halopsa_list_kb_articles`, `halopsa_list_reports`, `halopsa_list_appointments`, `halopsa_list_projects` and `halopsa_list_opportunities` take `limit` (1-500) instead of `count`, with no alias, and return `count`, `more_available` and the rows like the other lists. They page with `pageinate=true` (`/Actions` also gets `count`, the only limit its spec lists), and rows are cut to `limit` when HaloPSA ignores the paging: `halopsa_list_appointments` sent `count`, which `/Appointment` doesn't take, so `count=10` returned every appointment. Appointments filter by agent with `agents`, the parameter `/Appointment` takes, instead of `agent_id`, and rows for other agents are dropped. `halopsa_list_reports` takes `search`. `halopsa_list_projects` reads one row more than `limit` to report `more_available`, and `halopsa_get_contract_utilisation` reads up to 500 contracts
- **BREAKING:** `halopsa_whoami` takes `probe_permissions=true` to run the endpoint probes `halopsa_capabilities` ran, plus probes for sales (`/Opportunities`), quotes, projects, timesheets and feedback; probes ask for one row and don't download the body; `halopsa_auth_status` returns the login URL `halopsa_get_login_url` returned
- **BREAKING:** `halopsa_db_catalog` replaces the four schema browsing tools, and `halopsa_db_reference` with `domain` returns that domain's ERD
- **BREAKING:** `halopsa_list_projects` and `halopsa_list_opportunities` are in the opt-in `sales` toolset, so they're off by default
- **BREAKING:** `halopsa_list_tickets` and `halopsa_list_opportunities` return a plain-text excerpt of `details` instead of the full text: HTML tags removed, whitespace collapsed, at most 240 characters, ending in `…` when cut, with an `excerpt_note` naming `halopsa_get_ticket` for the full text. `halopsa_list_kb_articles` does the same for `description`, `resolution` and `notes` (full text from `halopsa_get_kb_article`) and `halopsa_list_reports` for `sql` (`halopsa_get_report_definition`). `halopsa_list_actions` keeps whole notes. Long automated ticket bodies made a short ticket list exceed clients' tool-output limits
- HaloPSA's reason for a 4xx is now part of the error (`POST /api/Actions failed (400): Resolution Category is mandatory`): the `Message` of a JSON body or short plain text, cleaned, secret-like values masked, at most 300 characters. 5xx bodies, HTML and stack traces are never included; `HALOPSA_LOG_UPSTREAM_ERRORS` logging is unchanged. A 403 without a message, which HaloPSA sends when the agent's role or the API application lacks access, reads `GET /api/Opportunities failed (403): your HaloPSA account isn't allowed to do this (check the agent's role or the API application's permissions).`
- `HALOPSA_READ_ONLY=true` now also refuses the typed write tools and applying `halopsa_setup_cache_webhook`
- Typed results mask secret-like fields like the raw API tools do and are trimmed to the same size budget
- The README is reorganised for 2.0: quick start, every tool with its MCP annotations, the write policy, caching, webhook receiver, event inbox, workflow worker and channel, MCP protocol support and limits, one configuration table with every setting the server reads, Helm, security, metrics and troubleshooting. CONTRIBUTING covers the module layout, Wolverine code generation, Docker build and test commands, Redis tests and CodeQL. `.env.example` drops `HALOPSA_REDIRECT_URI`, which nothing reads, and the Helm values table lists the chart's real `dcrAllowedRedirectUris` default
- `scripts/local-mcp.sh` can run several instances at once (Claude Desktop starts one for chats and another for Cowork and Code sessions; the second failed on the fixed container name), and passes `HALOPSA_CACHE_*` settings from `.env`. The README has a macOS / Claude Desktop setup
- The read cache covers every catalog operation. `halopsa_api_get` caches by the operation's area: the `reference` tier for lookup-like areas (status, outcome, ticket type, category, lookup, team, agent, tax, currency, holidays, field info and more, listed in the overlay's `reference_areas`), `entity` for paths with an id, `list` for collections; read-sensitive and unlocked blocked reads are still never cached. Typed tools, raw reads and webhooks share resource tags (`c:<resource>`, `e:<resource>:<id>`), so a typed write and an `halopsa_api_invoke` write evict the same entries
- `halopsa_api_invoke` writes evict only their own resource (the record when its id is in the path or body, and its collections) plus a small dependency map in the overlay (actions and attachments evict their ticket, timesheet events the timesheet, sites and users their client, invoice payments and lines the invoice), instead of every cached read. A write whose resource can't be determined still evicts tenant-wide. Each write logs `api_write_cache` with the eviction scope, and `/metrics` adds `halopsa_mcp_cache_invalidations_total{scope}`

### Fixed
- Boolean tool arguments sent as the strings "true" or "false" (as clients with an older tool list send new parameters) bind instead of being refused
- Workflow worker: `propose_changes` accepted any category text, so a nested category split across `category_1` and `category_2` was recorded and HaloPSA kept only the parent. Each `category_N` value is now checked against HaloPSA's category list N (`/Category?type_id=N`, read at most once per run); a match is stored as HaloPSA spells it, and an unknown value, an empty list or a list HaloPSA won't return is refused before the proposal is recorded, with up to five closest values and, for a split nested category, the single value to use. The tool schema and the system prompt say that each `category_N` is a separate list and a nested category is one value `Parent>Child` in one field, taken from `list_lookups`
- `halopsa_get_schema` pointed at the removed `halopsa_db_columns` for the tickets table; it names `halopsa_db_catalog` with `table`. A test now fails when a tool or parameter description, the session or channel instructions, or the schema cheat sheet names a tool the server doesn't register
- `halopsa_upsert_timesheet_event` failed for every new entry: HaloPSA requires `event_type`, which the tool never sent. New entries on a ticket now default to type 0; new entries without a ticket must set `event_type` (new parameter), because HaloPSA records type 0 without a ticket as a new closed ticket. The tool descriptions and results also say that HaloPSA adds a "Log Time" action to the ticket for every save, keeps them when an entry is updated or deleted, so ticket time must be corrected on the ticket
- `halopsa_get_timesheet` declared `id` as required although its description allowed `agent_id` and `date`, so a call with only a date failed inside the MCP SDK with a generic "An error occurred invoking" error. `id` is optional now and the tool asks for `id`, or `agent_id` and `date`
- A missing required argument or an argument of the wrong JSON type is refused before the call as `Invalid request: <parameter> is required.` or `… must be an integer.` and logged as `rejected`, instead of surfacing as a generic error logged as `exception`
- `MCP_ENABLED_TOOLS` refused calls to other tools but still listed them in `tools/list`; the toolset and allowlist filter now applies after the tools are registered
- Setting `HALOPSA_PUBLIC_URL` (or `PUBLIC_BASE_URL`) to a different address than `AUTH_BASE_URL` also moved the OAuth protected resource and the HaloPSA redirect URI to it, so sign-ins failed with `invalid_target` or a redirect HaloPSA rejected. The authorization server, discovery metadata, the canonical resource (`${AUTH_BASE_URL}/mcp`) and the HaloPSA callback now follow `AUTH_BASE_URL`; `${HALOPSA_PUBLIC_URL}/mcp` is also accepted as a resource. Login links and the `halopsa_setup_cache_webhook` target use the public URL. Deployments that set both to the same value are unchanged
- `halopsa_query` reported SQL that HaloPSA rejected as "Query returned 0 rows" and dumped the raw report. HaloPSA answers such queries with `report.loaded=false` and `report.load_error`; the tool now returns a HaloPSA error with that message (redacted and capped like other HaloPSA 4xx reasons), a column suggestion for an invalid column name, and a hint that `ORDER BY` needs `TOP N` and that column names are database names. An empty result no longer includes the raw report either


## [1.0.37] - 2026-12-08

### Changed
- `HALOPSA_DPKEY_CERT_FILE` (PFX, password in `HALOPSA_DPKEY_CERT_PASSWORD`) encrypts the DataProtection key ring at rest; without it the server logs that the keys are unprotected
- Tool descriptions no longer tell every user's model that the user is in Pacific Time, and timesheet `utcOffset` no longer defaults to 480 (PST, which is also wrong during daylight time). Set `HALOPSA_TIMEZONE` (IANA id) to name the organisation's time zone in the session instructions and to compute an omitted `utcOffset` for the timesheet's date; unset means UTC. The image now includes `tzdata`
- The bundled HaloPSA schema catalog and ERDs no longer include one tenant's custom fields and custom tables

### Fixed
- **Security:** stateful MCP sessions weren't bound to the user who opened them, so another signed-in user who learned a session id could send requests on it. The authenticated MCP session is now the request's user, and the SDK rejects anyone else with 403
- **Security:** token, OAuth-flow and client-registration stores accepted plaintext JSON when decryption failed, so anyone who could write the volume or Redis could plant sessions. Undecryptable payloads are now ignored

## [1.0.36] - 2026-12-08

### Changed
- Tool audit logs identify the user by an MCP session hint instead of the bearer, which now changes on every refresh
- **Security:** the release workflow scans the arm64 image too (only amd64 was scanned, though both were pushed), and installs and runs the CycloneDX tool before logging in to Docker Hub rather than after
- **Security:** both Dockerfile base images are pinned by digest as well as tag (Dependabot keeps them current)
- **Security:** the Helm NetworkPolicy no longer allows egress to the cloud metadata endpoint by default (`networkPolicy.allowImds`); it allows Redis egress when `halopsa.tokenStore.backend=redis`, and the ingress controller namespace is configurable (`networkPolicy.ingressNamespace`)
- The Helm chart defaults `dcrAllowedRedirectUris` to the Claude callbacks and adds `dcrAllowAnyRedirect`
- docker-compose defaults `MCP_ALLOW_OPEN_DCR` to 0 (1 silently overrode a configured initial access token) and publishes on 127.0.0.1 only
- `scripts/local-mcp.sh` runs the working tree as a local stdio MCP server in Docker for testing against a real tenant (see CONTRIBUTING)
- `HALOPSA_LOG_UPSTREAM_ERRORS=1` (off by default) logs a cleaned 500-character excerpt of HaloPSA 4xx response bodies to diagnose rejected requests
- CI fails when the CHANGELOG version and the Helm chart `version`/`appVersion` disagree; the release workflow also checks the tag and creates the GitHub release from the CHANGELOG section
- Dependabot groups related packages, covers the test project, and skips framework major versions (those move with a deliberate .NET upgrade)
- CodeQL code scanning (C# and GitHub Actions, `security-and-quality` queries) on PRs, master and weekly
- `dotnet format` cleanup (unused usings, braces) and small analyzer fixes; build warnings down from ~1,550 to ~1,420
- Wolverine handler code is pre-generated (`TypeLoadMode.Static`, `scripts/wolverine-codegen.sh`) instead of compiled with Roslyn at runtime; `WolverineFx.RuntimeCompilation` removed. CI fails if the generated code is stale
- Types are `internal` except Wolverine's required public surface (handlers, messages, middleware and the services their signatures expose); CS1591 is off for this application. Build warnings down to ~120
- `NoWarn` trimmed from 33 rules to the 15 that still have hits; nullable warnings (CS8602/CS8604/CS8625) are no longer suppressed. Test-only suppressions moved to the test project, which now builds with zero warnings
- Request-path logging (`/mcp` middleware, tool and handler audit, HaloPSA client) uses source-generated `LoggerMessage` with named event IDs; message text is unchanged. The build now has zero warnings
- MCP tools split by domain (`HaloPsaMcpTools.*.cs`) with one shared dispatch helper; mutations are named as commands (`CreateTicketCommand`, `UpdateTicketCommand`, `AddActionCommand`, `CreateTimesheetCommand`, `UpdateTimesheetCommand`, `UpsertTimesheetEventCommand`) under `Modules/HaloPsa/Commands`
- MCP request cancellation now reaches the HaloPSA HTTP call (tools → Wolverine → handlers → `HaloPsaClient`); `halopsa_query` and `halopsa_auth_status` keep their timeouts, linked to the request
- `ITokenStore` is async end to end: the Redis backend no longer makes blocking calls on the request path, and active-session counts use one batched `MGET` instead of a blocking round-trip per session. CI runs the Redis store tests against a real Redis
- `Program.cs` reduced to mode selection; HTTP and stdio hosts share one registration path (`Modules/Hosting`)
- CI smoke-tests the built image in HTTP mode (`/health`, `/ready`, OAuth metadata, 401 on `/mcp`) and stdio mode (`tools/list`, stdout carries only JSON-RPC)
- CI collects line coverage (coverlet; generated code excluded) and posts a per-area table to the job summary
- End-to-end OAuth tests through the real HTTP host: discovery, client registration, authorize, HaloPSA callback, PKCE code exchange, authenticated `/mcp` tool call reaching HaloPSA with the session's token, refresh-token rotation and replay rejection
- Request tests for 32 HaloPSA handlers (method, path, query parameters, body fields, count caps), plus a check that fails when a new handler has no request test
- `TreatWarningsAsErrors` is on (NuGet vulnerability warnings excepted; CI's package scan gates those)

### Documentation
- README: the configuration table matches the code (removed `HALOPSA_REDIRECT_URI`, which nothing reads; added `HALOPSA_AUTO_OPEN_LOGIN` and the `PUBLIC_BASE_URL` alias; corrected `LOG_FORMAT` and `HALOPSA_SCHEMA_PATH`), the tools list covers all 47 tools, and the session notes reflect 2026-07-28 clients. The Helm chart no longer sets the unused `HALOPSA_REDIRECT_URI`
- README: the Helm chart is installed from a checkout of the release tag (it isn't published to a chart repository)

### Fixed
- **Security:** MCP access tokens now expire. Each one lasts `MCP_ACCESS_TOKEN_TTL_SECONDS` (default 3600, 300–86400); an expired bearer gets `401 invalid_token` and is never refreshed upstream, and `expires_in` from `/token` reports this lifetime instead of HaloPSA's. Upstream HaloPSA refresh behind a valid bearer is unchanged
- **Security:** the refresh grant rotates both tokens: it returns a new `mcp_` access token with the new `mcr_` refresh token, and the old pair stops working at once. Previously the bearer never changed, so a leaked one worked indefinitely
- **Security:** sessions have an absolute lifetime of `MCP_SESSION_MAX_AGE_DAYS` (default 30, 1–365) from sign-in. Older sessions are removed and refresh returns `invalid_grant`; Redis TTLs no longer slide past it. Desktop stdio sessions also end at this age and need a new sign-in
- **Security:** presenting a refresh token that was already rotated revokes the whole session (with a warning in the log), and rotation is atomic: of two concurrent refreshes with one token only one succeeds (file store under its lock, Redis in a conditional transaction)
- **Security:** the Redis store no longer uses bearer or refresh tokens as key names, set members or values. Sessions are keyed by an internal session id and tokens appear only as SHA-256 hashes; the HaloPSA refresh lock key no longer contains the bearer. Existing sessions in both stores move to the new layout on first use without a new sign-in, and their current refresh token works once
- **Security:** Redis OAuth flow entries (HaloPSA tokens behind an authorization code, the PKCE verifier) are encrypted with DataProtection like the other stores. Sign-ins in progress during the upgrade must be restarted
- **Security:** the OAuth rate limiter gave every caller-chosen `client_id` or `Bearer` value its own bucket, so one client could bypass it by varying them. It now always keys on the client IP, split further only by a registered `client_id`
- **Security:** HTTP mode no longer serves the desktop status page `/`, which scanned every session on each anonymous request and revealed whether anyone was signed in. `/login` returns a static "reconnect your connector" page instead of starting a login whose session no client could use
- **Security:** `/metrics` is no longer served without `MCP_METRICS_TOKEN`, and the token check is constant-time
- **Security:** HaloPSA endpoints are logged without query strings or line breaks, so search terms in `halopsa_api_call` paths don't reach logs and can't forge log lines; the `resource` parameter logged by `/authorize` is cleaned the same way
- HaloPSA responses larger than 32 MB are refused instead of being buffered whole
- **Security:** `halopsa_api_call` refused nothing on `/api/Report`, so a POST there ran any SQL without the `halopsa_query` guard. POST/PUT to `/api/Report*` is now refused, and any `sql` value in a body must pass the guard
- **Security:** the SQL guard missed a second statement without `;` (T-SQL runs `SELECT 1 WAITFOR DELAY …` or `SELECT 1 DISABLE TRIGGER …` as two statements) and `SELECT … INTO` after a parenthesis. It now also parses the query with Microsoft's T-SQL parser and requires exactly one SELECT with no INTO, OPENROWSET, OPENQUERY or OPENDATASOURCE
- Input the server refuses (such as a guarded `halopsa_api_call`) now comes back as a tool error with the reason, instead of a generic "An error occurred"
- **Security:** `--http` now refuses to start with open client registration and no redirect allowlist. The startup check promised in SECURITY.md never ran, so a default deployment let anyone register a client with their own redirect URI and phish users into issuing MCP tokens to it. Set `MCP_DCR_ALLOWED_REDIRECT_URIS` or `MCP_DCR_INITIAL_ACCESS_TOKEN`; `MCP_DCR_ALLOW_ANY_REDIRECT=1` skips the check for local testing
- **Security:** `/authorize` enforces `MCP_DCR_ALLOWED_REDIRECT_URIS` too, so tightening it cuts off clients registered before the change
- `halopsa_query` reported "0 rows" for every result: HaloPSA returns the rows under `report.rows`, and only a top-level `rows` was read. Both shapes are read now, which also fixes `halopsa_get_contract_utilisation`'s hours
- `halopsa_get_outcomes` returned only IDs and colours: the field list didn't include HaloPSA's `outcome` name field
- `halopsa_create_ticket` never worked: it sent a single JSON object, but HaloPSA's `POST /api/Tickets` requires an array. It also gains optional `category` and `impact`, which tenants can make mandatory, and reports the new ticket's ID when HaloPSA returns an array
- HaloPSA API failures reached MCP clients only as "An error occurred invoking …". Tools now return a tool error with the operation and status code (e.g. `HaloPSA error: POST /api/Tickets failed (400).`); upstream response bodies stay out, as before
- Flaky tests: classes that set the same environment variables (`MCP_HTTP_STATELESS`, the DCR settings) ran in parallel; all tests that change process-wide state now share one serial collection
- Raw SQL is logged at Trace instead of Debug, so HTTP mode (Debug for the HaloPSA namespace) records only the length and hash
- `HaloPsaClient` never received a logger, so none of its request, response, failure or SQL-fingerprint logging ran; it now logs through `ILoggerFactory`
- HTTP mode without stateless (the default for the file token backend) refused MCP clients on the 2026-07-28 protocol revision with `-32022`; it now gives initialize-handshake clients a session and serves newer clients statelessly (`HttpServerSessionMode.StatefulForInitializeClients`). `MCP_HTTP_IDLE_TIMEOUT_MINUTES` now only applies when set
- `halopsa_update_ticket` with `user_id` always failed: it queried non-existent `FAULTS` columns and cast `JsonElement` values with `Convert.ToInt32`. It now reads the user's `client_id`/`site_id` from `/api/Users/{id}`
- `halopsa_get_contract_utilisation` threw `InvalidCastException` whenever the hours query returned rows
- CodeQL findings: request path and method are stripped of line breaks before logging (log forging); the OAuth token-exchange request/response and port-probe listeners are disposed; `Path.Combine` → `Path.Join`
- `halopsa_get_contract_utilisation` validates `startDate`/`endDate` as ISO 8601 instead of putting raw input into its SQL

## [1.0.35] - 2026-12-08

### Changed
- Upgraded to .NET 11 (SDK 11.0.100, `aspnet:11.0-alpine` runtime image); ASP.NET Core packages, Serilog.AspNetCore and Microsoft.OpenApi moved to their .NET 11-compatible majors
- Release job runs in the protected `release` environment; workflows hardened and Trivy pinned to a patched version
- Helm chart version and `appVersion` synced to 1.0.35

### Fixed
- `halopsa_whoami` claims output no longer leaks a pooled `JsonDocument`

### Dependencies
- WolverineFx / WolverineFx.RuntimeCompilation 6.61.0 → 6.67.1
- ModelContextProtocol / ModelContextProtocol.AspNetCore 2.3.1 → 2.4.1
- StackExchange.Redis 3.4.31 → 3.5.0
- sigstore/cosign-installer 4.1.3 → 4.1.4

## [1.0.34] - 2026-11-05

### Changed
- Docker builds use NuGet lockfile restore (`--locked-mode`) to match CI
- Trivy scan results published to GitHub Actions job summary

### Fixed
- Alpine OpenSSL CVE-2026-45447 via `apk upgrade` in runtime image
- `/mcp` returned 500 on the default file token-store backend: the Redis connection is now registered only when `HALOPSA_TOKEN_STORE_BACKEND=redis`

## [1.0.23] - 2026-06-11

### Security
- Encrypt Redis session payloads at rest
- Session revocation API wired through `ITokenStore`
- API path guard restricts `halopsa_api_call` to `/api/` GET/POST/PUT
- HTTP startup guards require DCR initial access token in production modes
- Log redaction for HaloPSA upstream responses
- CI: Trivy image scan on PRs; release workflow scans before push
- Pin GitHub Actions to commit SHAs; Helm supports `image.digest`

### Added
- Pluggable token stores: file (default) and Redis (HA)
- Desktop stdio setup tool and auto-login on MCP connect
- OSS documentation: LICENSE, CONTRIBUTING, SECURITY

## [1.0.19] - earlier

Initial public semver releases with OAuth 2.1, SQL guard, Helm chart, timesheet tools, and schema catalog.

[Unreleased]: https://github.com/redanthrax/halopsa-mcp/compare/v1.0.23...HEAD
[1.0.23]: https://github.com/redanthrax/halopsa-mcp/releases/tag/v1.0.23
[1.0.19]: https://github.com/redanthrax/halopsa-mcp/releases/tag/v1.0.19
