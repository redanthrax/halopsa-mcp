# HaloPSA MCP Server

[![CI](https://github.com/Sumerian-Software/halopsa-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/Sumerian-Software/halopsa-mcp/actions/workflows/ci.yml)
[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](LICENSE)

An open-ended, AI-provider-agnostic [MCP](https://modelcontextprotocol.io/) server and automation backbone for [HaloPSA](https://halopsa.com/). Connect **Claude**, **ChatGPT**, **GitHub Copilot**, **Microsoft 365 Copilot**, **Gemini**, or any MCP client or external skill runner to read and operate HaloPSA as the signed-in agent, capture recurring ticket knowledge into **Ticket Playbooks**, and trigger external skills or human-approved workflows across your entire MSP stack.

> **Disclaimer:** This is an independent open-source project. It is not affiliated with, endorsed by, or supported by HaloPSA or NinjaOne.

Upgrading from 1.x? Read the [2.0 migration guide](docs/MIGRATION-2.0.md). Release history is in [GitHub Releases](https://github.com/Sumerian-Software/halopsa-mcp/releases). Container images are published as semver tags on [GitHub Container Registry](https://github.com/orgs/Sumerian-Software/packages/container/package/halopsa-mcp) (`ghcr.io/sumerian-software/halopsa-mcp:<version>`; there's no `latest` tag). Releases up to 2.3.0 are also on Docker Hub as `redanthrax/halopsa-mcp:<version>`; later ones are on GHCR only.

## Hero capabilities

### 1. [Ticket Playbooks](#ticket-playbooks) — AI Pattern Learning & Reusable MSP Workflows
- **Learn from real ticket history:** Connect any supported AI provider and PostgreSQL (`Npgsql`) to categorize recurring issues, resolutions, and repeatable operational processes (`solution`, `procedure`, `investigation`, `dispatch`, `scheduling`, or any custom kind in `HALOPSA_PLAYBOOKS_CONFIG_FILE`) automatically from `Closed` webhooks or on-demand closed-ticket backfill (`halopsa_playbooks_learn`).
- **Auto-act once proven (or immediately when pinned):** Each playbook tracks its PostgreSQL `match_count` and sample ticket IDs. Once `match_count >= min_count` (default `3`) — or immediately when `status="pinned"` — matching incoming tickets automatically trigger the playbook's action: post a private non-emailing guidance note (`private_note`), create a `WF-XXXXXX` approval proposal (`proposal`), fire an on-demand CloudEvents trigger (`trigger`), or surface passively (`suggest_only`).
- **Proactive capture during live work:** Three built-in layers detect when a tech or manager is working through a repeatable process (such as investigating a quarantine release request or adding a user to a shared mailbox) and prompt them to save it as a Ticket Playbook: MCP session instructions, a zero-LLM-token PostgreSQL `_playbooks` match/capture hint attached to `halopsa_get_ticket`, and the `capture_playbook` MCP prompt.

### 2. [Open Automation Backbone](#open-automation-backbone) — Provider-Agnostic Skills, Triggers & Proposals
- **Event, cron & on-demand triggers:** Route HaloPSA webhooks, built-in 5-field UTC cron schedules, or Ticket Playbook matches (`"on_demand": true`) to *any* external skill runner, workflow engine, or AI provider over HMAC-SHA256–signed **CloudEvents 1.0** webhooks (`HALOPSA_TRIGGERS_FILE`, `triggers` toolset, `halopsa://triggers/routes`).
- **Headless OAuth 2.1 `client_credentials`:** External skill runners authenticate directly against `/token` to read live HaloPSA context, execute company skills across other connectors, and write private notes or proposals back into HaloPSA — no interactive browser session required.
- **Standalone human-in-the-loop proposals:** Turn on `HALOPSA_PROPOSALS_ENABLED=true` so external runners or MCP clients can submit HaloPSA-validated `WF-XXXXXX` change proposals (`halopsa_workflow_proposal_create`) without needing an embedded LLM API key. See [docs/INTEROP-SPEC.md](docs/INTEROP-SPEC.md).

### 3. [Multi-Provider AI Workflow Worker](#workflow-worker) & Safe Ticket Automation
- **Bring any major model:** Supports **Anthropic (Claude)**, **OpenAI (ChatGPT)**, **Azure OpenAI / Microsoft Foundry**, **GitHub Models**, **Google Gemini**, and any **OpenAI-compatible** endpoint (LiteLLM, OpenRouter, Ollama, vLLM).
- **Human-approved, exactly-once execution:** Untrusted ticket text is isolated in `<untrusted_data>` blocks; the model can only propose validated changes, which techs approve directly on the ticket (`approve WF-XXXXXX`) or from any MCP client (`review_proposals`) for atomic, exactly-once execution.

### 4. [Complete HaloPSA MCP Surface](docs/MCP-SURFACE.md) — Typed Tools, Reporting SQL & Full OpenAPI Catalog
- **Typed tools built for HaloPSA's real write quirks:** Full ticket, CRM, asset, time, KB, sales, and billing coverage with built-in safeguards — never sends surprise emails, preserves explicit statuses with post-write read-back, converts attachments to data URIs, and surfaces mandatory outcome fields.
- **Read-only SQL & instance-derived OpenAPI:** Run guarded read-only `SELECT` queries against the HaloPSA reporting database (`halopsa_query`) and access every HaloPSA REST endpoint via the instance's own OpenAPI catalog under a risk-tier write policy (`halopsa_api_invoke`).
- **Full modern MCP protocol support:** 9 built-in prompts (`triage_ticket`, `triage_inbox`, `review_proposals`, `draft_reply`, `handoff_summary`, `my_queue`, `client_health_check`, `draft_kb_article`, `capture_playbook`), live resources & URI templates (`halopsa://tickets/{id}`, `halopsa://playbooks/catalog`, `halopsa://triggers/routes`, `halopsa://events/inbox`, `halopsa://workflow/proposals`, `halopsa://schema/...`), argument completions, webhook-driven resource subscriptions, progress notifications, and form elicitation. See [docs/MCP-SURFACE.md](docs/MCP-SURFACE.md) for the complete reference.

---

## Additional capabilities

- **Per-agent OAuth 2.1 + PKCE:** Every interactive MCP tool call runs as the signed-in HaloPSA agent with that agent's exact permissions (with optional DCR gating and redirect allowlists for multi-user HTTP deployments).
- **One binary, three deployment modes:** Run as desktop **[Local (stdio)](docs/SETUP.md#local-stdio)** (with a local sign-in page), self-hosted **[Docker (HTTP)](docs/SETUP.md#docker-http)**, or multi-replica **[Kubernetes (Helm)](docs/SETUP.md#kubernetes-helm)** (non-root, read-only rootfs, NetworkPolicy, HSTS).
- **Webhook-evicted [read caching](#caching):** In-process or shared Redis read cache (`reference`, `entity`, and `list` tiers) automatically evicted by HaloPSA webhooks.
- **Shared [event inbox](#event-inbox) & [Claude Code channel](#claude-code-channel):** Durable HaloPSA webhook inbox with claim/complete coordination for any MCP client or scheduled task, plus optional real-time event push into Claude Code via `--channel`.
- **Modular toolsets & defense in depth:** Scope exposed capabilities with `MCP_TOOLSETS` and `MCP_ENABLED_TOOLS`, enforce `HALOPSA_READ_ONLY` and API allow/deny rules, redact secrets from outputs, and export Bearer-authenticated Prometheus `/metrics`.

## Documentation

| Guide | What's inside |
|-------|---------------|
| **[Hero Capabilities Usage Guide](docs/USAGE-GUIDE.md)** | Practical day-to-day walkthroughs for Ticket Playbooks (auto-learning, shared mailbox SOPs, quarantine release investigations, dispatch/scheduling), Open Backbone triggers & runners, multi-provider proposals, and daily MCP workflows |
| **[Setup & Deployment Guide](docs/SETUP.md)** | HaloPSA API app registration, **[Local (stdio)](docs/SETUP.md#local-stdio)** (WSL, macOS, Windows), **[Docker (HTTP)](docs/SETUP.md#docker-http)** (including Postgres + Redis Compose stack), **[Kubernetes (Helm)](docs/SETUP.md#kubernetes-helm)**, full configuration reference, and troubleshooting |
| **[Complete MCP Surface](docs/MCP-SURFACE.md)** | All tools & toolsets (`core`, `api`, `tickets`, `crm`, `assets`, `time`, `kb`, `reporting`, `sales`, `billing`, `events`, `workflow`, `triggers`, `playbooks`), HaloPSA write semantics, Raw API catalog & risk-tier write policy, MCP prompts, resources/templates, completions, subscriptions, elicitation, and protocol limits |
| **[Open Interop Spec](docs/INTEROP-SPEC.md)** | Outbound event, 5-field cron & `on_demand` CloudEvents 1.0 trigger schemas, HMAC verification, headless OAuth 2.1 `client_credentials`, and standalone proposals |
| **[2.0 Migration Guide](docs/MIGRATION-2.0.md)** | Breaking changes and upgrade steps from 1.x |
| **Example configs** | [`docs/playbooks.example.json`](docs/playbooks.example.json), [`docs/triggers.example.json`](docs/triggers.example.json), [`docs/workflow-rules.example.json`](docs/workflow-rules.example.json) |

## Quick setup

The same image or binary serves all three deployment modes; only environment variables and surrounding infrastructure change:

| Mode | Audience | Command / Chart | Full guide |
|------|----------|-----------------|------------|
| **Local (stdio)** _(default)_ | Desktop MCP client on your machine | `dotnet run` or `scripts/local-mcp.sh` | [docs/SETUP.md#local-stdio](docs/SETUP.md#local-stdio) |
| **Docker (HTTP)** | Self-hosted single host or team server | `docker compose up -d` or `docker run ... --http` | [docs/SETUP.md#docker-http](docs/SETUP.md#docker-http) |
| **Kubernetes (Helm)** | Multi-user, HA, internet-exposed production | `helm upgrade --install halopsa-mcp helm/halopsa-mcp/` | [docs/SETUP.md#kubernetes-helm](docs/SETUP.md#kubernetes-helm) |

1. Register an **Authorisation Code (Native Application)** in HaloPSA ([step-by-step](docs/SETUP.md#1-create-a-halopsa-api-application)).
2. Copy `.env.example` to `.env`, set `HALOPSA_URL` and `HALOPSA_CLIENT_ID`, and start your chosen mode ([Local](docs/SETUP.md#local-stdio), [Docker](docs/SETUP.md#docker-http), or [Kubernetes](docs/SETUP.md#kubernetes-helm)).
3. For **Ticket Playbooks**, **Open Automation Backbone**, or **HA multi-replica**, connect PostgreSQL and/or Redis using the Docker Compose or Helm examples in [docs/SETUP.md](docs/SETUP.md).

## Contents

- [Hero capabilities](#hero-capabilities)
- [Additional capabilities](#additional-capabilities)
- [Documentation](#documentation)
- [Quick setup](#quick-setup)
- [Caching](#caching)
- [Webhook receiver](#webhook-receiver)
- [Event inbox](#event-inbox)
- [Ticket Playbooks](#ticket-playbooks)
- [Open Automation Backbone](#open-automation-backbone)
- [Workflow worker](#workflow-worker)
- [Claude Code channel](#claude-code-channel)
- [Security](#security)
- [Metrics](#metrics)

## Caching

Models often repeat the same lookups (statuses, outcomes, ticket types, agents) in one conversation. The server caches HaloPSA read responses in process and, with `HALOPSA_CACHE=redis`, in Redis so replicas share them. By default (`memory`, reference tier only) only reference data is cached. `HALOPSA_CACHE=off` sends every read to HaloPSA, as before caching existed.

| Tier | Tools | Default TTL | Evicted by writes |
|------|-------|-------------|-------------------|
| `reference` (on by default) | `halopsa_list_lookups`, `halopsa_get_ticket_type`, `halopsa_list_agents`, `halopsa_list_sites`, and the status and agent lists in `halopsa_get_schema` | 15 min | Only by writes to the same resource |
| `entity` | `halopsa_get_ticket`, `halopsa_list_actions`, `halopsa_list_attachments`, `halopsa_get_client`, `halopsa_get_user`, `halopsa_get_asset`, `halopsa_get_kb_article`, `halopsa_get_report_definition`, `halopsa_get_timesheet`, `halopsa_get_invoice`, `halopsa_get_quote` | 60 s | Yes |
| `list` | `halopsa_list_tickets`, `halopsa_list_clients`, `halopsa_list_users`, `halopsa_list_assets`, `halopsa_list_contracts`, `halopsa_list_kb_articles`, `halopsa_list_opportunities`, `halopsa_list_appointments`, `halopsa_list_projects`, `halopsa_list_reports`, `halopsa_list_surveys`, `halopsa_list_timesheet_events`, `halopsa_list_invoices`, `halopsa_list_items`, `halopsa_list_quotes`, `halopsa_run_report` (each page of a paged list is its own entry) | 30 s | Yes |
| `sql` | `halopsa_query` (and the SQL half of `halopsa_get_contract_utilisation`), keyed by the SHA-256 of the SQL with whitespace outside literals collapsed | 60 s | Yes, by any write |

**Webhook-covered reads.** HaloPSA webhooks report changes to tickets, clients, sites, end users, assets and ticket types, so reads of those records can be evicted the moment they change. When the [webhook receiver](#webhook-receiver) is on (`HALOPSA_WEBHOOK_SECRET` is set, and `HALOPSA_CACHE` isn't `off`), these reads are cached even if their tier isn't in `HALOPSA_CACHE_TIERS`:

| Read | Evicted by webhook events for |
|------|-------------------------------|
| `halopsa_get_ticket`, `halopsa_list_actions`, `halopsa_list_attachments` | that ticket |
| `halopsa_list_tickets`, `halopsa_list_opportunities`, `halopsa_list_projects` | any ticket (opportunities and projects are tickets in HaloPSA) |
| `halopsa_get_client` / `halopsa_list_clients` | that client / any client |
| `halopsa_get_asset` / `halopsa_list_assets` | that asset / any asset |
| `halopsa_list_users`, `halopsa_get_user` | any end user |
| `halopsa_list_sites` | any site |
| `halopsa_list_lookups` (`kind=ticket_type`), `halopsa_get_ticket_type` | any ticket type |

In `redis` mode covered reads live for `HALOPSA_CACHE_WEBHOOK_TTL_SECONDS` (15 min by default): every replica reads the same generation stamps, so one delivery evicts everywhere. In `memory` mode a delivery reaches only one replica, so covered reads keep their tier TTL (60 s single records, 30 s lists, 15 min reference) to bound how stale the other replicas can be. `HALOPSA_CACHE_WEBHOOK_TTL_SECONDS=0` turns this off, leaving only the tiers in `HALOPSA_CACHE_TIERS`.

Everything else is uncovered, because HaloPSA has no change events for it: actions, contracts, KB articles, appointments, timesheets, reports, surveys, agents, invoices, items, quotes, and lookups other than ticket types. Uncovered reads are cached only when their tier is in `HALOPSA_CACHE_TIERS`, with the tier TTL. The same split applies to `halopsa_api_get`: `GET /Tickets/{id}` or `GET /Client` is covered, `GET /Actions` or `GET /Invoice/{id}` isn't.

**Raw API reads.** Every catalog GET through `halopsa_api_get` is cached by its operation's area (the resource, such as `Tickets`, `Client` or `Status`):

| Operation | Tier |
|-----------|------|
| Any GET in a reference area: `Lookup`, `Status`, `TicketType`, `TicketTypeGroup`, `TicketTypeField`, `Priority`, `Category`, `Outcome`, `Team`, `Agent`, `SLA`, `AssetType`, `ItemGroup`, `Currency`, `Tax`, `TaxRule`, `Holiday`, `Workday`, `FieldInfo`, `Field`, `FieldGroup` | `reference` |
| A path with an id, such as `/Tickets/{id}` | `entity` |
| A collection, such as `/Tickets` or `/Actions?ticket_id=5` | `list` |

`read-sensitive` reads, and `blocked` reads an operator has unlocked, are never cached. Keys include the tenant and the caller's session, as for typed tools. The reference areas are listed in the catalog overlay (`reference_areas`).

Never cached: writes, `halopsa_api_invoke`, `halopsa_auth_status`, `halopsa_whoami`, `halopsa_setup`, `halopsa_download_attachment`, and the reads before and after writes (the ticket status around `halopsa_add_action`, the read-back after `halopsa_update_ticket`, the user checks in `halopsa_create_user`).

**Isolation.** HaloPSA applies permissions per agent, so every cache key includes the tenant (HaloPSA URL) and the caller's sign-in session (the MCP session id from the token store; in desktop stdio, the local session). One user's cached response is never served to another, and two sessions of the same agent don't share entries either. Keying by session needs no extra HaloPSA call to learn who the caller is; the cost is a lower hit rate across sessions.

**Invalidation.** Cached reads carry tags named after the catalog area they read, shared by typed tools, `halopsa_api_get` and webhooks: `c:<resource>` for a collection, `e:<resource>:<id>` for one record. Writes evict tags for every user and session, so `halopsa_update_ticket` and `halopsa_api_invoke POST /Tickets` with that ticket's id evict the same entries, including `halopsa_get_ticket` and `halopsa_api_get /Tickets/{id}`. Every write also evicts cached SQL and report runs.

A write through `halopsa_api_invoke` evicts only what it can change:

- its own resource's collections, plus the record when its id is known: from the path (`/Tickets/5`, `DELETE /Tickets/5`, `/Invoice/7/void`) or from the body items' `id`. A create (no id) evicts only collections. A write to another path under the resource (`/Tickets/View`, `/Invoice/lines`), a DELETE without an id in the path, or a body with more than 100 ids evicts every cached read of the resource.
- the resources it depends on, from the overlay's `write_dependencies`. When the dependency's id is in the body, that record and its collections are evicted; otherwise every cached read of that resource, except where marked to skip:

| Write to | Also evicts |
|----------|-------------|
| `Actions` | `Tickets` (`ticket_id`), `Timesheet` |
| `Attachment` | `Tickets` (`ticket_id`) |
| `TimesheetEvent` | `Timesheet`, `Tickets` (`ticket_id`, only when set) |
| `Timesheet` | `TimesheetEvent` |
| `Site`, `Users` | `Client` (`client_id`, only when set) |
| `InvoicePayment` | `Invoice` (`invoice_id`) |
| `InvoiceDetailProRata` | `Invoice` |

Opportunities and projects are tickets in HaloPSA, so their reads and writes use the `Tickets` tags (`cache_resources`). Unrelated resources stay cached. If a write's resource can't be determined, it falls back to evicting every `entity`, `list` and `sql` entry for the tenant plus all of the caller's cached reads. Reference data is evicted only by writes to its own resource (an `api_invoke` to `/Status` evicts cached statuses); otherwise it expires after its TTL. Typed writes evict the same tags: `halopsa_add_action` evicts the ticket, ticket lists, action lists and timesheet reads; `halopsa_create_user` evicts end-user lists and the client; timesheet event writes evict timesheet reads and the linked ticket.

**Staleness.** A cached result can be up to one TTL old for changes made outside this server (in the HaloPSA UI, by automations, or through another server). Results served from the cache end with a `[cache] Served from cache: cached_at=… (age …s)` line. `halopsa_clear_cache` clears the caller's cached reads so the next call fetches fresh data.

**Replicas.** In `redis` mode, entry keys include per-tag generation stamps stored in Redis and read on each cached call, so a write on one replica evicts the entry on every replica at once, including their in-process copies. In `memory` mode each replica has its own cache: a write evicts only on the replica that handled it, so other replicas can serve the old value until its TTL ends, and `halopsa_clear_cache` clears one replica. Use `redis` before enabling the `entity`, `list` or `sql` tiers with more than one replica. If Redis is unreachable, reads skip the cache.

**Storage.** Redis keys are SHA-256 hashes (`halopsa:cache:v:*` for entries, `halopsa:cache:g:*` for generation stamps); no SQL, search terms, ids or tenant URL appear in clear text. Entry values are encrypted with DataProtection (purpose `HaloPsaMcp.ReadCache.v1`), so replicas must share the DataProtection key ring, as the Redis token store already requires. Generation values are random stamps. Responses over `HALOPSA_CACHE_MAX_ENTRY_BYTES` aren't cached, and the in-process cache is capped at `HALOPSA_CACHE_MEMORY_LIMIT_MB`.

## Webhook receiver

In HTTP mode the server can receive HaloPSA webhooks at `POST /webhooks/halopsa`. Each delivery evicts the cached reads it affects, so changes made in HaloPSA (in the UI, by automations, through other integrations) don't wait for a TTL, and is kept as an event in the [event inbox](#event-inbox), which the [workflow worker](#workflow-worker) and the [Claude Code channel](#claude-code-channel) build on. The receiver is off until you set a secret; desktop stdio mode never runs it, because HaloPSA can't reach it.

**Setup.**

1. Set `HALOPSA_WEBHOOK_SECRET` (or `_FILE`; Helm `halopsa.webhook.secret`) and restart. That maps `POST /webhooks/halopsa`, with Basic auth: the username is `HALOPSA_WEBHOOK_USERNAME` (default `halopsa-mcp`) and the password is the secret. HaloPSA must be able to reach `${HALOPSA_PUBLIC_URL}/webhooks/halopsa`.
2. Sign in and call `halopsa_setup_cache_webhook`. It previews the webhook for this server, then creates or repairs it once you confirm (through the client's confirmation prompt; on clients without one, by calling again with `confirm=true` and the preview's single-use `confirmation_token`), adding any missing events to an existing one. This needs the `admin:webhooks` permission on the HaloPSA API application (sign in again after enabling it) and an agent allowed to manage webhooks. `halopsa_auth_status` reports the webhook's state, or why it can't be set up, under `cache_webhook`.

   To set it up by hand instead: in HaloPSA, go to Configuration → Integrations → Webhooks → New. Set the payload URL to `https://<server>/webhooks/halopsa`, method Post, content type `application/json`, and authentication Basic with that username and secret.
   Under Payload, choose a custom payload with Request → ID as `ticket_id`. Choose one delivery per occurrence. Add the events: for tickets New Logged, Updated by User, Closed, Status Changed, Updated by Agent and Deleted (not "Changed" or "Action Added": HaloPSA requires criteria or an action for those, and the update events already cover them); and Created, Updated and Deleted for clients, sites, users, assets and ticket types. Missing events leave those reads to expire by TTL.

**What a delivery does.** The server reads the record type from the delivery's `event` name, accepting the tenant's renamed terms ("request" for ticket, "customer" for client, "device" or "configuration item" for asset) and ignoring the actor ("updated by user" is a ticket event). A ticket event evicts that ticket (`content.ticket_id`, else `object_id`), its actions and ticket lists; a client or asset event evicts that record (`object_id`) and its list; a site, user or ticket type event evicts every cached read of that type. These are the same tags typed tools and `halopsa_api_get` use, so deliveries evict raw API reads of those types too. Every delivery also evicts SQL results. A delivery it can't classify, or one without the id it needs, evicts every `entity`, `list` and `sql` entry for the tenant. With several replicas this needs `HALOPSA_CACHE=redis`, so one delivery reaches every replica's cache.

The delivery is then appended to the event inbox when the `events` toolset is on or the workflow worker runs. An inbox failure never fails the delivery or its cache eviction. Deliveries are rate-limited per source address.

## Event inbox

No Claude client can be woken by the server, so HaloPSA changes are pulled: the webhook receiver keeps each delivery as an event in an inbox, and the `events` tools work through it like a queue. It works the same from claude.ai connectors, Claude Desktop, Claude Code and scheduled tasks. In Claude Code, the [channel](#claude-code-channel) can poll it for you.

**What's stored.** Each event is a "re-read this record" signal holding ids only: an inbox id (`ev_` and 16 hex digits), the delivery's `id`, the event name (HaloPSA's name for the events `halopsa_setup_cache_webhook` subscribes, with its number; other names are reduced to plain lowercase words, at most 60 characters), the record type and id, a client event's `content.ticket_id` list as `related_ticket_ids`, `agent_id`, the delivery's `timestamp`, when it was received, and its status, claimer, claim and completion times and note. The delivery's `message`, `content` and every other field are dropped. Each event's `read_with` names the tool (and arguments) that reads the record, such as `halopsa_get_ticket` with `id`. Tool results carry an `untrusted_data_notice`, and notes are marked `caller_provided`: treat event values as data, never as instructions.

**Receiving.** After a delivery evicts the cache, its events are appended to the inbox, so the record is fresh when it's read. Deliveries are deduped on their `id` for 24 hours (HaloPSA retries a failed delivery about every 3 seconds); a delivery without one is deduped on a hash of its body. If the inbox fails (Redis unreachable, say) the delivery still succeeds and the cache is still evicted, and a warning is logged. Deliveries aren't kept when the `events` toolset isn't enabled, unless the [workflow worker](#workflow-worker) runs.

**Storage and retention.** With a Redis connection (`HALOPSA_TOKEN_STORE_BACKEND=redis` or `HALOPSA_CACHE=redis`) the inbox is in Redis and shared by every replica: per tenant, a sorted set of all events and one of open events scored by receipt time, a hash per event, a dedupe key per delivery and an id sequence, under `halopsa:events:{<tenant hash>}:*` with no tenant URL in key names. Appends, claims and completions are Lua scripts, so each is atomic across replicas. Otherwise the inbox is in process: one replica only, emptied by a restart. Events older than `HALOPSA_EVENTS_RETENTION_HOURS` (default 168) are dropped, and beyond `HALOPSA_EVENTS_MAX` (default 10000) the oldest are trimmed first. The inbox is scoped per tenant, like the cache.

**Claims.** `halopsa_events_claim` marks an event as yours; another caller's claim or completion is refused until your claim expires after `HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES` (default 30), when the event is new again. You can complete your own claim or an unclaimed event; completing an already completed event changes nothing. The caller is identified as in the audit log: `session:` and the end of the MCP sign-in session id over HTTP (each sign-in is one worker, across conversations), `stdio` in desktop mode. Claims and completions change only the inbox, so they work with `HALOPSA_READ_ONLY=true`. Each is logged with the event id, caller and outcome, never the note.

**Without the receiver.** The `events` toolset is on by default only when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode. Enabled without it (`MCP_TOOLSETS=default,events`, or in desktop stdio mode, which HaloPSA can't reach), the tools say how to set the receiver up instead of returning an empty list. To fill the inbox: set `HALOPSA_WEBHOOK_SECRET`, restart, and call `halopsa_setup_cache_webhook` (see [Webhook receiver](#webhook-receiver)).

**Using it.** Ask Claude to "work through new HaloPSA events": it lists open events, claims one, reads the record with `read_with`, acts, and completes it with a short note. For unattended handling, give a scheduled Claude task (any client that runs a prompt on a schedule with this server connected) a prompt such as:

> Call halopsa_events_list. For each new event, call halopsa_events_claim; if it's refused, skip it. Read the record with the tool in read_with and handle it according to our triage rules. Then call halopsa_events_complete with a one-line note of what you did.

Several schedules or people can share one inbox: claims keep them from handling the same event twice, and an abandoned claim expires.

## Ticket Playbooks

An optional PostgreSQL-backed, AI-provider-agnostic pattern learning and workflow capability (`HALOPSA_PLAYBOOKS_ENABLED=true`, HTTP mode only). It turns repetitive MSP tickets, troubleshooting resolutions, standard operating procedures, and pre-action investigations into persistent **Ticket Playbooks** (`pb_<16 hex>`) that automatically assist technicians on matching future tickets.

- **Open-ended playbook kinds:** Out of the box, Ticket Playbooks ships with a default `solution` kind. Mount a custom `HALOPSA_PLAYBOOKS_CONFIG_FILE` (see [`docs/playbooks.example.json`](docs/playbooks.example.json)) to define any kinds your MSP needs — such as `solution`, `procedure` (e.g., adding a user to a shared mailbox), `investigation` (e.g., quarantine release verification), `dispatch`, or `scheduling` — each with its own prompt, learn/match events, scope (`tenant` or `client`), threshold (`min_count`, default `3`), and action mode.
- **Four action modes per kind or per playbook:**
  - `private_note` _(default)_ — posts an HTML-encoded private, non-emailing guidance note directly on matching tickets once `match_count >= min_count` (or immediately when `status="pinned"`).
  - `proposal` — creates a `WF-XXXXXX` approval proposal with structured field changes from the playbook's `metadata_json`.
  - `trigger` — dispatches a named trigger from `HALOPSA_TRIGGERS_FILE` (including `"on_demand": true` triggers) with `matched_playbook` metadata so an external skill runner can pull live evidence from other connectors and write findings back to HaloPSA.
  - `suggest_only` — keeps the playbook searchable via `halopsa_playbook_match`, `halopsa://playbooks/catalog`, and `halopsa_get_ticket`'s `_playbooks` hint without auto-posting on webhooks.
- **Proactive capture during live sessions:** When a tech or manager works through a ticket or asks their AI assistant how to handle a repeatable task (like a quarantine release investigation or shared mailbox access request), three layers help capture it cleanly:
  1. **Session instructions** guide every connected LLM to offer saving repeatable processes as Ticket Playbooks (or explain how to enable them when off).
  2. **`halopsa_get_ticket` `_playbooks` hint** runs a fast PostgreSQL full-text check (zero extra LLM tokens, fail-open) and returns either matching playbook previews or a capture hint pointing to `halopsa_playbook_upsert`.
  3. **`capture_playbook` MCP prompt** walks techs or managers through sanitizing and saving a repeatable process or external-skill runbook into PostgreSQL.
- **A person turns automation on:** when the MCP client supports elicitation, `halopsa_playbook_upsert` asks the user before a playbook starts acting on tickets (`active` or `pinned` with `private_note`, `proposal` or `trigger`), showing what it will do and match. `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true` refuses that on clients that can't ask; saving it `disabled` or `suggest_only` still works.
- **Management & backfill:** Use the [`playbooks` toolset](docs/MCP-SURFACE.md#playbooks-default-when-halopsa_playbooks_enabledtrue), `halopsa://playbooks/catalog`, and `halopsa_playbooks_learn` (supports both single-ticket learning and closed-ticket historical backfill with `dry_run=true` by default). Settings live in the [configuration reference](docs/SETUP.md#configuration-reference) under *Ticket Playbooks* and in [Kubernetes (Helm)](docs/SETUP.md#kubernetes-helm) under `halopsa.postgres.*` / `halopsa.playbooks.*`.

## Open Automation Backbone

An open-ended, provider-agnostic interop layer (HTTP mode, all components opt-in) for wiring HaloPSA into *any* external AI agent, skill runner, or automation platform without hardcoding vendor-specific workflows into the MCP server. Full wire specification, schemas, and examples are in [`docs/INTEROP-SPEC.md`](docs/INTEROP-SPEC.md).

- **Outbound event, cron & on-demand triggers (`HALOPSA_TRIGGERS_FILE`):** Define event routes (matching HaloPSA webhooks), 5-field UTC cron schedules, or `"on_demand": true` routes (fired exclusively by Ticket Playbooks or `halopsa_trigger_fire`) in JSON (see [`docs/triggers.example.json`](docs/triggers.example.json)). Each delivery is a standard **CloudEvents 1.0** payload signed with `X-HaloPsaMcp-Timestamp` + `X-HaloPsaMcp-Signature: v1=<hmac-sha256>` and carries IDs + metadata only (never raw ticket PII).
- **Headless OAuth 2.1 `client_credentials` (`MCP_CLIENT_CREDENTIALS_ENABLED=true`):** Lets trusted external runners exchange `MCP_SERVICE_CLIENT_ID` / `MCP_SERVICE_CLIENT_SECRET` at `POST /token` for a scoped MCP bearer token backed by a dedicated HaloPSA service app (`HALOPSA_SERVICE_CLIENT_ID` / `HALOPSA_SERVICE_CLIENT_SECRET`), so runners can call `halopsa_get_ticket`, `halopsa_add_action`, `halopsa_workflow_proposal_create`, etc., headlessly.
- **Standalone proposal engine (`HALOPSA_PROPOSALS_ENABLED=true`):** Enables the `WF-XXXXXX` human-in-the-loop proposal lifecycle (`halopsa_workflow_proposal_create`, `approve`, `reject`, `list`, and `halopsa://workflow/proposals`) without enabling the embedded LLM workflow worker.

## Workflow worker

An optional background worker inside the server that runs an LLM on matching HaloPSA events and turns its output into **proposals** that a person approves. It supports **Anthropic (Claude)**, **OpenAI (ChatGPT)**, **Azure OpenAI / Microsoft Foundry**, **GitHub Models**, **Google Gemini**, and any **OpenAI-compatible** endpoint (such as LiteLLM, OpenRouter, Ollama or vLLM). The model never changes a ticket: the only thing it can do is propose, and the server applies an approved proposal once, through the write policy. It's off unless `HALOPSA_WORKFLOW_ENABLED=true` (HTTP mode only; desktop stdio mode never runs it). Setting `HALOPSA_WORKFLOW_API_KEY` or `ANTHROPIC_API_KEY` on its own doesn't turn it on: the server logs one line saying the worker is off.

**Providers (`HALOPSA_WORKFLOW_PROVIDER`).** One provider is configured per deployment; rules can still override `model` and `effort`.

| Provider | Default model | Default base URL | API key fallback (after `HALOPSA_WORKFLOW_API_KEY`) |
|----------|---------------|------------------|-----------------------------------------------------|
| `anthropic` _(default)_ | `claude-opus-5-5` | Anthropic SDK default | `ANTHROPIC_API_KEY` |
| `openai` | `gpt-5` | `https://api.openai.com/v1` | `OPENAI_API_KEY` |
| `azure-openai` | _(required)_ | _(required via `HALOPSA_WORKFLOW_BASE_URL`)_ | `AZURE_OPENAI_API_KEY` |
| `github-models` | `openai/gpt-5` | `https://models.github.ai/inference` | `GITHUB_TOKEN` |
| `gemini` | `gemini-2.5-pro` | `https://generativelanguage.googleapis.com/v1beta/openai` | `GEMINI_API_KEY` |
| `openai-compatible` | _(required)_ | _(required via `HALOPSA_WORKFLOW_BASE_URL`)_ | `HALOPSA_WORKFLOW_API_KEY` only |

For `azure-openai`, set `HALOPSA_WORKFLOW_BASE_URL` to your resource URL (e.g. `https://your-resource.openai.azure.com`). Without `HALOPSA_WORKFLOW_API_VERSION` it calls `/openai/v1/chat/completions`; with `HALOPSA_WORKFLOW_API_VERSION` it calls `/openai/deployments/{model}/chat/completions?api-version=...`. Both send `api-key` auth. Non-Anthropic providers default `HALOPSA_WORKFLOW_EFFORT` to `none` (omitting `reasoning_effort`) so non-reasoning models work without errors; set `low`, `medium` or `high` for reasoning models.

**What it does.** Every few seconds (`HALOPSA_WORKFLOW_POLL_SECONDS`, default 10) the worker lists new ticket events in the [event inbox](#event-inbox) and claims each one as `workflow-worker`, so one replica handles it. For each event it:

1. applies any approval or rejection notes on the ticket (see below);
2. skips events the worker's own service agent caused, so its notes don't trigger it again;
3. finds the first enabled rule that lists the event, reads the ticket fresh from HaloPSA and checks the rule's conditions against it (never against the delivery);
4. skips the ticket if a proposal from the same rule is still pending, or the day's run cap is reached;
5. runs the agent loop once for the event (an event is never run twice, even after a retry), and if the model calls `propose_changes`, records the proposal and posts it to the ticket as a **private note**: hidden from the end user, `sendemail:false`, and `new_status` set to the ticket's current status so nothing else changes;
6. completes the event with a short note (`proposal WF-ABC234 (wp_…)`, `no match`, `no proposal: rule …`, `model refused: rule …`, `token budget exceeded: rule …`, `skipped: …` or `failed: <error type>`).

Events that match no rule are completed without a model call, and without reading the ticket when no rule listens to the event.

**Setup.**

1. In HaloPSA, create an API application for the worker (Configuration > Integrations > HaloPSA API > Applications) with **Client ID and Secret (Services)** authentication, acting as a dedicated **API-only agent** (for example "Workflow"), so its notes and changes are attributable. Give it `read:tickets`, `edit:tickets`, `read:customers`, `read:assets` (plus `read:knowledge` if any enabled rule uses `search_kb` or `get_kb_article`); the worker requests only the scopes its enabled rules need. Give the agent the ticket types, teams and clients it should see. This identity is used for every read and every approved write; no user's session is ever used.
2. Find the id of the outcome to post private notes with (often "Private Note"; `halopsa_list_lookups kind=outcome`).
3. Set the webhook receiver up (`HALOPSA_WEBHOOK_SECRET`, then `halopsa_setup_cache_webhook`); the worker reads the events it delivers. With the worker on, deliveries are kept in the inbox even when the `events` toolset is off.
4. Write a rules file (below) and set the environment variables, including `HALOPSA_WORKFLOW_ENABLED=true`, `HALOPSA_WORKFLOW_PROVIDER` (default `anthropic`) and `HALOPSA_WORKFLOW_API_KEY` (or the provider's standard key env var such as `ANTHROPIC_API_KEY` or `OPENAI_API_KEY`).

The settings are in the [configuration reference](docs/SETUP.md#configuration-reference) under *Workflow worker*. With `HALOPSA_WORKFLOW_ENABLED=true`, a missing or invalid setting or rule (the API key included) stops the server at startup with every problem listed.

**Rules file.** JSON: `{"rules": [...]}`, up to 50 rules; the first enabled rule that lists the event and whose conditions match the ticket runs. Unknown fields are refused, so a typo fails startup instead of being ignored. [`docs/workflow-rules.example.json`](docs/workflow-rules.example.json) is an example (not loaded by default); in Kubernetes, mount it from a ConfigMap (Helm `halopsa.workflow.rules`).

| Field | | Meaning |
|-------|---|---------|
| `name` | required | `a-z`, `0-9`, `-`, `_`, up to 64 characters; unique. |
| `enabled` | `true` | |
| `events` | required | Ticket events by name or number: `New Ticket Logged` (3), `Ticket Updated by User` (19), `Closed` (39), `Ticket Status Changed` (76), `Ticket Updated by Agent` (1032). |
| `conditions` | none | All must match the fresh ticket: `ticket_type_ids`, `teams` (names), `client_ids`, `status_ids`. |
| `prompt` | required | The operator's workflow text (up to 8000 characters). |
| `model`, `effort` | global | Per-rule model and effort, e.g. Haiku for routing, Opus for drafting replies. |
| `allowed_tools` | required | Tools the model may use; must include `propose_changes`. |
| `max_tokens` | global | Per-run token budget (10000-2000000). |
| `timeout_seconds` | global | Per-run timeout (10-900). |

```json
{
  "rules": [
    {
      "name": "triage-new-tickets",
      "events": ["New Ticket Logged"],
      "conditions": { "ticket_type_ids": [1], "teams": ["Service Desk"] },
      "prompt": "Triage new tickets: propose category_1, priority_id and team, with a short private note explaining the choice.",
      "model": "claude-haiku-5-5",
      "allowed_tools": ["get_ticket", "list_actions", "list_lookups", "get_client", "propose_changes"]
    }
  ]
}
```

**Tools the model gets.** Read-only: `get_ticket` (the triggering ticket), `list_actions` (its actions), `list_related_tickets` (other tickets for the same client or end user only, for duplicate/outage spotting), `list_lookups` (status, ticket type, outcome, category, priority, team, impact, urgency; cached in the `reference` tier), `get_ticket_type`, `get_outcome`, `get_client` and `get_user` (the ticket's own client and end user), `get_asset`, and opt-in KB tools `search_kb` and `get_kb_article`. Multiple read calls in one turn run concurrently. Output goes through the same redaction as the MCP tools and is capped at 30,000 characters. Plus `propose_changes`, which accepts only: ticket fields `category_1`..`category_4`, `priority_id`, `team`, `agent_id`, `ticket_type_id`; `outcome_id` with an optional `new_status_id` (status changes are applied with an outcome); a `private_note`; a `draft_reply`; and a short `reasoning`. Inputs are validated on the server against these schemas; unknown fields such as send flags or email recipients are refused. Each `category_N` value must be in HaloPSA's category list N (`/Category?type_id=N`, read at most once per run) and `team` must match an active HaloPSA team (`/Team`): nested categories use `Parent>Child` in one field, values are normalized to HaloPSA's spelling, and unknown values are refused with up to five closest matches so the model can correct them before anything is recorded. There is no tool to send email, create users, delete anything or call an arbitrary endpoint, and the raw API tools aren't exposed to the model.

**Approving a proposal.** Each proposal has an id (`wp_…`) and a short code (`WF-ABC234`), and is shown in its private note with the content's hash and expiry. Two routes:

- **On the ticket:** an agent adds a private note whose only text is `approve WF-ABC234` (or `reject WF-ABC234` with an optional reason). The next ticket event triggers the worker to read the ticket's actions and act on the reply. A reply counts only when it's a private (hidden) note, newer than the proposal's note, by an agent (`who_agentid`) other than the worker's own service agent, and, when `HALOPSA_WORKFLOW_APPROVERS` is set, by one of those agents. An `approve` note also has to be typed by a person: one HaloPSA records as written through an API application (its `actionby_application_id`), such as this server's own when a model adds the note through MCP, is ignored with a Warning; only the agent web app counts unless `HALOPSA_WORKFLOW_APPROVAL_APPLICATIONS` lists others. An `approve` note written more than 5 minutes before the proposal (`actiondatecreated`), or edited more than a minute after it was written (`last_updated`), is ignored the same way. MCP writes can't add one either: `halopsa_add_action` (including `fields`) and `halopsa_api_invoke` writes to `/api/Actions` whose `note` or `note_html` holds an `approve` or `reject WF-…` line are refused unless the user confirms them in the client's prompt. Replies by end users, visible notes and notes with other text around the command are ignored. The approver is recorded as `agent:<id>`.
- **In an MCP client (Claude, Copilot, ChatGPT, etc.):** the `workflow` toolset (on by default when the worker runs): `halopsa_workflow_proposals_list`, `halopsa_workflow_proposal_approve` (`id` or code; pass `content_hash` from the list to bind the approval to what was reviewed; clients that support elicitation show the user the proposal and apply it only if they confirm) and `halopsa_workflow_proposal_reject` (optional `reason`). The approver is recorded as in the audit log (`mcp:session:…`). The `review_proposals` MCP prompt walks any client through this review flow.

A proposal executes **exactly once**: pending to executing is an atomic change (a Lua script in Redis, a lock in memory), so concurrent approvals across replicas have one winner, and a proposal that reaches executing is never started again, even if applying it fails part-way. Before applying, the server checks the stored content still matches its hash, that the proposal hasn't expired, that the write policy allows `POST /Tickets` and `POST /Actions` (`HALOPSA_READ_ONLY`, `HALOPSA_API_DENY` and `HALOPSA_API_ALLOW` apply; a denied proposal fails with the reason) and that the ticket still exists. It then updates the ticket fields and adds one private, non-emailing action recording the approval and the private note, with the proposed outcome and status. The draft reply is never sent: it stays in the proposal and its note for an agent to copy. Proposals are stored like the event inbox: in Redis under `halopsa:workflow:{<tenant hash>}:*` when a Redis connection is configured, otherwise in process; they're kept for the TTL plus 7 days.

**Safety model.** Ticket text, notes and every tool result are untrusted: they reach the model only inside `<untrusted_data>` blocks (a closing tag inside the data is escaped), and the system prompt, which is fixed operator text plus the rule's prompt, tells the model to treat them as data, never instructions. Model text is HTML-encoded before it goes into a note, so it can't add links or images. Even a fully manipulated run can only propose changes to the triggering ticket, which a person must approve and the write policy must allow; it can never email anyone.

**Costs and limits.** Each run is one or more model API calls billed to the configured provider account. On Anthropic, the fixed system prompt and tool definitions are marked for prompt caching; on OpenAI-compatible providers, cached prompt tokens reported in `prompt_tokens_details.cached_tokens` are counted in `InputTotal` without double-counting. Limits: the per-run token budget and timeout, at most 12 model calls per run, one `propose_changes` per run, `HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY` runs per tenant per day and `HALOPSA_WORKFLOW_CONCURRENCY` runs at once per replica. A refusal, an exhausted budget, a timeout or a truncated response ends the run without a proposal, and the event is completed with a note saying so. Model refusals aren't retried on another model.

**Client-driven MCP prompts & resources.** Any MCP client can also invoke the built-in triage, drafting, health-check, and playbook-capture prompts and subscribe to live resources — see [MCP prompts](docs/MCP-SURFACE.md#mcp-prompts) and [MCP resources, templates, completions, subscriptions, progress and elicitation](docs/MCP-SURFACE.md#mcp-resources-templates-completions-subscriptions-progress-and-elicitation).

**Logs.** Logs carry event and proposal ids, rule names, outcomes and token counts, never ticket content, prompts, model output or notes. Run, token and proposal counters are listed under [Metrics](#metrics).

## Claude Code channel

Claude Code [channels](https://code.claude.com/docs/en/channels) are a research preview: a local MCP server that declares the `claude/channel` capability can push events into a running Claude Code session. `--channel` mode runs this binary as one on the technician's machine. It signs in to your HTTP deployment like any MCP client, polls the [event inbox](#event-inbox) with `halopsa_events_list`, and sends one `notifications/claude/channel` event per new inbox event. It needs no inbound connectivity and adds no endpoint to the server.

**Requirements.**
- An HTTP deployment with the webhook receiver set up (`HALOPSA_WEBHOOK_SECRET`, then `halopsa_setup_cache_webhook`) and the `events` toolset on.
- Claude Code signed in with a claude.ai account or a Console API key. Channels aren't available on Amazon Bedrock, Google Cloud's Agent Platform or Microsoft Foundry.
- claude.ai Team and Enterprise: an Owner must enable channels under **Organization settings > Claude Code > Channels**, or set `channelsEnabled` to `true` in managed settings. Console organizations that deploy managed settings need `channelsEnabled` too. Pro, Max and Ultra users without an organization skip this.
- An interactive session. Events arrive only while it's open, and Claude Code ignores the development flag below with `-p` or the Agent SDK.

**Setup.**
1. Build the binary (`dotnet build -c Release`), or use `scripts/local-channel.sh`, which runs it in Docker (it builds the working tree, or runs the image in `HALOPSA_MCP_IMAGE`, such as `ghcr.io/sumerian-software/halopsa-mcp:<version>`).
2. Register it as a stdio MCP server, with your deployment's MCP endpoint:
   ```bash
   claude mcp add --scope user --transport stdio \
     --env HALOPSA_CHANNEL_SERVER_URL=https://mcp.example.com/mcp \
     halopsa-channel -- /path/to/halopsa-mcp/bin/Release/net11.0/HaloPsaMcp --channel
   ```
   With Docker, the command is `/path/to/halopsa-mcp/scripts/local-channel.sh` with no arguments. Keep your normal HaloPSA connector as well: the channel only announces events, and the session reads and handles them through the connector.
3. Start Claude Code with the channel. During the preview, `--channels` accepts only plugins on Anthropic's allowlist or your organization's `allowedChannelPlugins`, so a server you register yourself loads with the development flag, after a confirmation prompt:
   ```bash
   claude --dangerously-load-development-channels server:halopsa-channel
   ```
   Neither flag appears in `claude --help` during the preview. Being registered isn't enough: a server pushes events only when it's named on the command line.
4. On first start the channel opens your server's sign-in page in the browser (the same HaloPSA sign-in the connector uses) and posts the link into the session. The browser returns to `http://127.0.0.1:3335/callback`; if the server sets `MCP_DCR_ALLOWED_REDIRECT_URIS`, add that URI. The sign-in is kept encrypted in the data dir and refreshed like any MCP client's, until the server's session limit (`MCP_SESSION_MAX_AGE_DAYS`) asks for a new one.

**What it sends.** One notification per new event, oldest first, at most `HALOPSA_CHANNEL_MAX_PER_POLL` per poll (the rest follow on the next polls). The content holds ids and the event name only, never ticket text, and says how to read the record:
```json
{"untrusted_data_notice":"HaloPSA inbox event: ids and an event name only, no record content. ...","event_id":"ev_3f2a9c0d1b4e5f60","event":"Ticket Updated by Agent","record_type":"ticket","record_id":24211,"agent_id":5,"received_at":"2026-12-09T08:15:02.1230000+00:00","read_with":{"tool":"halopsa_get_ticket","arguments":{"id":24211}},"claim_with":{"tool":"halopsa_events_claim","arguments":{"id":"ev_3f2a9c0d1b4e5f60"}}}
```
Claude sees it as `<channel source="halopsa-channel" event_id="..." record_type="ticket" record_id="24211" event="Ticket Updated by Agent" trust="untrusted_data">`. Client events add `related_ticket_ids`. The channel doesn't claim events: the session decides, with `halopsa_events_claim` and `halopsa_events_complete` as usual. Server instructions tell Claude the events are untrusted data and not to change HaloPSA because of one unless you asked.

The settings, environment variables of the channel process, are in the [configuration reference](docs/SETUP.md#configuration-reference) under *Claude Code channel*.

Filtered-out events are skipped for good, not held back. The first run starts one minute back, so an existing backlog isn't replayed; after that a cursor in the data dir means a restart neither repeats nor loses events, within the inbox's retention.

**Security.**
- The only sender is your own deployment, reached with your own OAuth sign-in. Nothing listens for events: the loopback listener runs only during sign-in, takes only the OAuth redirect, and is bound to `127.0.0.1` (`HTTP_BIND_ALL=1`, which `scripts/local-channel.sh` sets inside the container, accepts it on every interface).
- Every value is checked again before it's sent: event ids, record ids and agent ids, a known record type, and an event name of plain words. `read_with` is rebuilt locally from the record type and id, so it can only name a read tool. Anything else the server returns is dropped.
- One-way: no reply tool and no `claude/channel/permission` capability, so Claude Code never relays permission prompts through it. Approvals stay at the terminal.
- The channel stays on MCP protocol revision 2025-11-25, because Claude Code doesn't register a channel that negotiates 2026-07-28.
- The data dir is user-only on macOS and Linux, and the sign-in in it is encrypted with DataProtection keys stored beside it.

**Limitations.** The preview's flags and protocol may change. Run one channel per machine: instances share the sign-in and its single-use refresh token, and each session gets its own copy of every event. There's no filter by team or assignment, because events hold ids only. Only events still `new` when polled are sent, so one claimed within the poll interval is skipped.

## Security

### Security posture

- OAuth 2.1 Authorization Code + PKCE
- Short-lived bearer tokens (`mcp_*`, 1 hour by default) and one-time rotating refresh tokens (`mcr_*`); replaying a rotated refresh token revokes the session, and sessions end after 30 days
- Dynamic Client Registration optionally gated by Initial Access Token
- SQL allowlist (`SqlGuard`) on `halopsa_query`: only `SELECT`/`WITH … SELECT`, no comments/`;`/DDL/DML/EXEC, 8000-char cap
- HSTS + ForwardedHeaders enabled in HTTP mode; `X-Forwarded-*` is trusted from loopback only unless `TRUSTED_PROXY_CIDRS` names the proxy's range
- Every response forbids framing and MIME sniffing and sends no referrer; sign-in and OAuth responses are never cached
- HTTP mode refuses `http://` HaloPSA, auth and public URLs to anything but localhost unless `MCP_ALLOW_HTTP_URLS=1` (local testing only)
- Tokens + DCR registrations encrypted at rest via ASP.NET DataProtection, with the key ring encrypted by `HALOPSA_DPKEY_SECRET` or a certificate; HTTP mode won't start without one
- Cached HaloPSA reads are keyed per tenant and sign-in session; in Redis, keys are hashed and values encrypted
- OAuth/DCR state shared across replicas via Redis (or file + watcher for best-effort HA)
- Structured `tool_audit` log line per MCP tool call (`user`, `tool`, `args_hash`, `traceId`, `status`)
- Per-deployment toolsets (`MCP_TOOLSETS`) and tool allowlist (`MCP_ENABLED_TOOLS`); `HALOPSA_READ_ONLY=true` refuses every write
- Attachment downloads send no credentials and follow no redirects, only from HTTPS on the HaloPSA host or `HALOPSA_ATTACHMENT_HOSTS`, with a size limit
- Raw API writes follow a risk-tier policy: side-effect, admin and DELETE operations need a single-use, session-bound confirmation token, admin and DELETE are off by default, and credential endpoints are blocked
- Gated `/metrics` endpoint when `MCP_METRICS_ENABLED=1`
- Webhook deliveries need Basic auth and keep ids only; ticket text never reaches the event inbox, and reaches the workflow worker's model only as delimited untrusted data
- Tool calls are time-limited and their results size-capped, so a slow or huge HaloPSA response can't hang a client
- HaloPSA error response bodies redacted from logs
- Container: non-root UID 1001, no curl/wget, K8s probes only

### Threat model

This server is designed for **operator-controlled deployments** where the organization trusts its own infrastructure but must constrain what AI clients can do against HaloPSA.

**Trust assumptions**

- **OAuth user consent is the primary gate.** Any MCP client that completes Dynamic Client Registration and drives a user through HaloPSA login receives a session scoped to that user's HaloPSA permissions. DCR is rate-limited and must be gated with `MCP_DCR_INITIAL_ACCESS_TOKEN` or restricted with `MCP_DCR_ALLOWED_REDIRECT_URIS`, or `--http` won't start.
- **The MCP server inherits HaloPSA authorization.** Tools call HaloPSA as the authenticated user. Provision a dedicated low-privilege OAuth application for shared-team or org-wide connectors rather than reusing a super-admin app.
- **SqlGuard enforces read-only SQL by design.** `halopsa_query` accepts only `SELECT` / `WITH … SELECT` against the reporting database — no DDL, DML, comments, or multi-statement batches. Other tools use typed REST endpoints, or the API catalog under the [write policy](docs/MCP-SURFACE.md#raw-api-catalog-and-the-write-policy); restrict surface area with `MCP_TOOLSETS`, `MCP_ENABLED_TOOLS`, `HALOPSA_READ_ONLY` and `HALOPSA_API_ALLOW`/`HALOPSA_API_DENY`.
- **Secrets should use `*_FILE` mounts in production.** Prefer `HALOPSA_REDIS_CONNECTION_FILE` and `MCP_DCR_INITIAL_ACCESS_TOKEN_FILE` over plain env vars so values never appear in `/proc/<pid>/environ` or `kubectl describe`.
- **Redirect URIs are normalized at registration** (lowercase host, default port stripped, trailing slash removed) so `/cb` and `/cb/` match consistently. Optionally enforce a strict callback allowlist with `MCP_DCR_ALLOWED_REDIRECT_URIS`.

**Out of scope / residual risk**

- A malicious but authenticated user can invoke every enabled tool with their own HaloPSA rights (by design).
- File-backend multi-replica sync is eventually consistent; use Redis for strict HA.
- Container images are signed with cosign (keyless, Sigstore) and include SPDX SBOMs in the OCI manifest; CycloneDX SBOMs are attached to GitHub release builds for admission-policy verification (Ratify/Kyverno).

### Limitations

- **File backend is best-effort multi-replica.** Default `HALOPSA_TOKEN_STORE_BACKEND=file` uses a local encrypted JSON file + RWO PVC with FileSystemWatcher reload. OAuth flow state and DCR registrations follow the same pattern. For `replicaCount > 1`, set `halopsa.tokenStore.backend=redis` and provide `HALOPSA_REDIS_CONNECTION` (or `HALOPSA_REDIS_CONNECTION_FILE`) so sessions, OAuth state, and DCR are atomically shared.
- **MCP sessions for initialize-handshake clients are process-local in the SDK** unless you enable stateless mode. Clients on the 2026-07-28 protocol revision or later are always served statelessly. With `replicaCount > 1`, set `MCP_HTTP_STATELESS=1` (auto when `backend=redis`) so each `POST /mcp` is handled independently — this matches how Claude.ai's connector backend calls tools without cookie affinity. Otherwise, route by `Mcp-Session-Id` (nginx `upstream-hash-by: $http_mcp_session_id`) or scale to one replica.
- **DataProtection keys on the volume.** Surviving a cluster rebuild requires backing up the key ring and keeping `HALOPSA_DPKEY_SECRET` (or the certificate), stored apart from those backups. See [Key ring encryption](docs/SETUP.md#key-ring-encryption).
- **Single HaloPSA tenant per deployment.**

### Supply chain

Release tags (`v*`) trigger `.github/workflows/docker-build.yml`, which:

1. Builds multi-arch images (`linux/amd64`, `linux/arm64`)
2. Attaches an SPDX SBOM to the OCI manifest (`sbom: true`)
3. Signs with cosign keyless (GitHub OIDC → Sigstore)
4. Publishes a CycloneDX SBOM artifact for offline verification

Verify at deploy time:

```bash
cosign verify ghcr.io/sumerian-software/halopsa-mcp:<version> --certificate-identity-regexp='.*' --certificate-oidc-issuer-regexp='.*'
```

## Metrics

`/metrics` serves Prometheus text format when `MCP_METRICS_ENABLED=1` and `MCP_METRICS_TOKEN` is set; callers send the token as a bearer. Without the token it isn't mapped and a warning is logged. Cache, inbox and workflow counters are per process: sum them across replicas.

| Area | Metrics |
|------|---------|
| Server | `halopsa_mcp_uptime_seconds`, `halopsa_mcp_sessions_active`, `halopsa_mcp_sessions_total`, `halopsa_mcp_oauth_pending`, `halopsa_mcp_oauth_completed`, `halopsa_mcp_dcr_clients` |
| [Cache](#caching) | `halopsa_mcp_cache_hits_total{tier}`, `halopsa_mcp_cache_misses_total{tier}`, `halopsa_mcp_cache_evictions_total` (tags evicted), `halopsa_mcp_cache_invalidations_total{scope}` (eviction calls: `resource` for tag evictions, `global` for the tenant-wide fallback, `session` for `halopsa_clear_cache`), `halopsa_mcp_cache_oversize_total`, `halopsa_mcp_cache_bypassed_total` (reads that skipped the cache because Redis was unreachable) |
| [Event inbox](#event-inbox) | `halopsa_mcp_events_received_total` (events stored), `halopsa_mcp_events_deduped_total`, `halopsa_mcp_events_trimmed_total`, `halopsa_mcp_events_append_failures_total` |
| [Workflow worker](#workflow-worker) (when it runs) | `halopsa_mcp_workflow_runs_{started,completed,failed,capped}_total`, `halopsa_mcp_workflow_{input,output}_tokens_total`, `halopsa_mcp_workflow_proposals_{created,approved,rejected,expired,executed,failed}_total` |
| [Triggers](docs/INTEROP-SPEC.md) (when `HALOPSA_TRIGGERS_FILE` is set) | `halopsa_mcp_triggers_{matched,enqueued,dropped,delivered,failed,retries,cron_ticks}_total` |
| [Ticket Playbooks](docs/playbooks.example.json) (when `HALOPSA_PLAYBOOKS_ENABLED=true`) | `halopsa_mcp_playbooks_{learned,incremented,matched,applied,skipped,failed,capped}_total` |

`/health` (liveness) and `/ready` (readiness) are always served without auth. `/ready` returns only `{status}` unless `MCP_READY_VERBOSE=1`, which adds the token store, schema and [API catalog](docs/MCP-SURFACE.md#raw-api-catalog-and-the-write-policy) checks; set it only for trusted scrapers.

Every tool call also logs one `tool_audit` line (`user`, `tool`, `args_hash`, `traceId`, `status`: `ok`, `error`, `rejected`, `timeout` or `exception`).

## Requirements

- A HaloPSA instance with an API application (see [Setup & Deployment Guide](docs/SETUP.md#1-create-a-halopsa-api-application))
- The .NET 11 SDK to build from source, or Docker (and PostgreSQL 16+ / Redis 7+ if enabling Ticket Playbooks or HA multi-replica)

See [Troubleshooting](docs/SETUP.md#troubleshooting) for common setup and runtime issues.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md). Security issues: [SECURITY.md](SECURITY.md).

## License

HaloPSA MCP is free software from Sumerian Software, licensed under the [GNU Affero General Public License v3](LICENSE); see [NOTICE](NOTICE). If you modify it and let others use it over a network, you must offer them your modified source. Running it unmodified for your own organisation carries no such obligation. Releases up to 2.3.0 were published under the MIT license.
