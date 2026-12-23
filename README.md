# HaloPSA MCP Server

[![CI](https://github.com/Sumerian-Software/halopsa-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/Sumerian-Software/halopsa-mcp/actions/workflows/ci.yml)
[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](LICENSE)

An [MCP](https://modelcontextprotocol.io/) server for [HaloPSA](https://halopsa.com/). Connect **Claude**, **ChatGPT**, **GitHub Copilot**, **Microsoft 365 Copilot**, **Gemini** or any other MCP client, and read and operate HaloPSA as the signed-in agent, with that agent's permissions.

> **Disclaimer:** This is an independent open-source project. It is not affiliated with, endorsed by, or supported by HaloPSA or NinjaOne.

Upgrading from 3.x? Read the [4.0 migration guide](docs/MIGRATION-4.0.md). From 1.x, start with the [2.0 one](docs/MIGRATION-2.0.md). Release history is in [GitHub Releases](https://github.com/Sumerian-Software/halopsa-mcp/releases). Container images are published as semver tags on [GitHub Container Registry](https://github.com/orgs/Sumerian-Software/packages/container/package/halopsa-mcp) (`ghcr.io/sumerian-software/halopsa-mcp:<version>`; there's no `latest` tag). Releases up to 2.3.0 are also on Docker Hub as `redanthrax/halopsa-mcp:<version>`; later ones are on GHCR only.

## What it does

- **Tools for everyday HaloPSA work:** tickets, clients, sites, users, assets, contracts, time, appointments, knowledge base, reports, quotes, orders, purchasing and invoices. See the [complete list](docs/MCP-SURFACE.md#tools-and-toolsets).
- **Writes that say what happened:** nothing emails a customer unless you ask, statuses are explicit, and saved records are read back so a field HaloPSA dropped is reported instead of called a success.
- **Reporting:** guarded read-only `SELECT` queries against the reporting database (`halopsa_query`), with an offline schema catalog to plan them.
- **Everything else in the API:** any HaloPSA REST endpoint through the instance's own OpenAPI catalog, under a [risk-tier write policy](docs/MCP-SURFACE.md#raw-api-catalog-and-the-write-policy).
- **The user confirms risky changes:** deletes, sends and admin changes ask through the client's own prompt when it has one.
- **MCP prompts and resources:** 7 prompts (such as `triage_ticket`, `my_queue` and `client_health_check`), live resources, completions, subscriptions and progress.

The server does no AI work of its own and runs no automations: scheduling, multi-step workflows and playbooks belong in the MCP client.

## Deployment and operations

- **Per-agent OAuth 2.1 + PKCE:** Every interactive MCP tool call runs as the signed-in HaloPSA agent with that agent's exact permissions (with optional DCR gating and redirect allowlists for multi-user HTTP deployments).
- **One binary, three deployment modes:** Run as desktop **[Local (stdio)](docs/SETUP.md#local-stdio)** (with a local sign-in page), self-hosted **[Docker (HTTP)](docs/SETUP.md#docker-http)**, or multi-replica **[Kubernetes (Helm)](docs/SETUP.md#kubernetes-helm)** (non-root, read-only rootfs, NetworkPolicy, HSTS).
- **Webhook-evicted [read caching](#caching):** In-process or shared Redis read cache (`reference`, `entity`, and `list` tiers) automatically evicted by HaloPSA webhooks.
- **Shared [event inbox](#event-inbox) & [Claude Code channel](#claude-code-channel):** Durable HaloPSA webhook inbox with claim/complete coordination for any MCP client or scheduled task, plus optional real-time event push into Claude Code via `--channel`.
- **Modular toolsets & defense in depth:** Each user sees only the tools for areas their HaloPSA role can read. Narrow that further with `MCP_TOOLSETS` and `MCP_ENABLED_TOOLS`, enforce `HALOPSA_READ_ONLY` and API allow/deny rules, redact secrets from outputs, and export Bearer-authenticated Prometheus `/metrics`.

## Documentation

| Guide | What's inside |
|-------|---------------|
| **[Usage Guide](docs/USAGE-GUIDE.md)** | Worked examples: what to ask, which tools run and what comes back |
| **[Setup & Deployment Guide](docs/SETUP.md)** | HaloPSA API app registration, **[Local (stdio)](docs/SETUP.md#local-stdio)** (WSL, macOS, Windows), **[Docker (HTTP)](docs/SETUP.md#docker-http)** (including a Redis Compose stack), **[Kubernetes (Helm)](docs/SETUP.md#kubernetes-helm)**, full configuration reference, and troubleshooting |
| **[Complete MCP Surface](docs/MCP-SURFACE.md)** | All tools & toolsets (`core`, `api`, `tickets`, `crm`, `assets`, `time`, `kb`, `reporting`, `sales`, `billing`, `events`), HaloPSA write semantics, Raw API catalog & risk-tier write policy, MCP prompts, resources/templates, completions, subscriptions, elicitation, and protocol limits |
| **[4.0 Migration Guide](docs/MIGRATION-4.0.md)** | What 4.0 removed and changed, and how to upgrade |
| **[2.0 Migration Guide](docs/MIGRATION-2.0.md)** | Breaking changes and upgrade steps from 1.x |

## Quick setup

The same image or binary serves all three deployment modes; only environment variables and surrounding infrastructure change:

| Mode | Audience | Command / Chart | Full guide |
|------|----------|-----------------|------------|
| **Local (stdio)** _(default)_ | Desktop MCP client on your machine | `dotnet run` or `scripts/local-mcp.sh` | [docs/SETUP.md#local-stdio](docs/SETUP.md#local-stdio) |
| **Docker (HTTP)** | Self-hosted single host or team server | `docker compose up -d` or `docker run ... --http` | [docs/SETUP.md#docker-http](docs/SETUP.md#docker-http) |
| **Kubernetes (Helm)** | Multi-user, HA, internet-exposed production | `helm upgrade --install halopsa-mcp helm/halopsa-mcp/` | [docs/SETUP.md#kubernetes-helm](docs/SETUP.md#kubernetes-helm) |

1. Register an **Authorisation Code (Native Application)** in HaloPSA ([step-by-step](docs/SETUP.md#1-create-a-halopsa-api-application)).
2. Set `HALOPSA_URL` and `HALOPSA_CLIENT_ID` with `dotnet user-secrets` or as environment variables, and start your chosen mode ([Local](docs/SETUP.md#local-stdio), [Docker](docs/SETUP.md#docker-http), or [Kubernetes](docs/SETUP.md#kubernetes-helm)).
3. For several replicas, connect Redis using the Docker Compose or Helm examples in [docs/SETUP.md](docs/SETUP.md).

## Contents

- [What it does](#what-it-does)
- [Deployment and operations](#deployment-and-operations)
- [Documentation](#documentation)
- [Quick setup](#quick-setup)
- [Caching](#caching)
- [Webhook receiver](#webhook-receiver)
- [Event inbox](#event-inbox)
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

In HTTP mode the server can receive HaloPSA webhooks at `POST /webhooks/halopsa`. Each delivery evicts the cached reads it affects, so changes made in HaloPSA (in the UI, by automations, through other integrations) don't wait for a TTL, and is kept as an event in the [event inbox](#event-inbox), which the [Claude Code channel](#claude-code-channel) builds on. The receiver is off until you set a secret; desktop stdio mode never runs it, because HaloPSA can't reach it.

**Setup.**

1. Set `HALOPSA_WEBHOOK_SECRET` (or `_FILE`; Helm `halopsa.webhook.secret`) and restart. That maps `POST /webhooks/halopsa`, with Basic auth: the username is `HALOPSA_WEBHOOK_USERNAME` (default `halopsa-mcp`) and the password is the secret. HaloPSA must be able to reach `${HALOPSA_PUBLIC_URL}/webhooks/halopsa`.
2. Sign in and call `halopsa_setup_cache_webhook`. It previews the webhook for this server, then creates or repairs it once you confirm (through the client's confirmation prompt; on clients without one, by calling again with `confirm=true` and the preview's single-use `confirmation_token`), adding any missing events to an existing one. This needs the `admin:webhooks` permission on the HaloPSA API application (sign in again after enabling it) and an agent allowed to manage webhooks. `halopsa_auth_status` reports the webhook's state, or why it can't be set up, under `cache_webhook`.

   To set it up by hand instead: in HaloPSA, go to Configuration → Integrations → Webhooks → New. Set the payload URL to `https://<server>/webhooks/halopsa`, method Post, content type `application/json`, and authentication Basic with that username and secret.
   Under Payload, choose a custom payload with Request → ID as `ticket_id`. Choose one delivery per occurrence. Add the events: for tickets New Logged, Updated by User, Closed, Status Changed, Updated by Agent and Deleted (not "Changed" or "Action Added": HaloPSA requires criteria or an action for those, and the update events already cover them); and Created, Updated and Deleted for clients, sites, users, assets and ticket types. Missing events leave those reads to expire by TTL.

**What a delivery does.** The server reads the record type from the delivery's `event` name, accepting the tenant's renamed terms ("request" for ticket, "customer" for client, "device" or "configuration item" for asset) and ignoring the actor ("updated by user" is a ticket event). A ticket event evicts that ticket (`content.ticket_id`, else `object_id`), its actions and ticket lists; a client or asset event evicts that record (`object_id`) and its list; a site, user or ticket type event evicts every cached read of that type. These are the same tags typed tools and `halopsa_api_get` use, so deliveries evict raw API reads of those types too. Every delivery also evicts SQL results. A delivery it can't classify, or one without the id it needs, evicts every `entity`, `list` and `sql` entry for the tenant. With several replicas this needs `HALOPSA_CACHE=redis`, so one delivery reaches every replica's cache.

The delivery is then appended to the event inbox when the `events` toolset is on. An inbox failure never fails the delivery or its cache eviction. Deliveries are rate-limited per source address.

## Event inbox

No Claude client can be woken by the server, so HaloPSA changes are pulled: the webhook receiver keeps each delivery as an event in an inbox, and the `events` tools work through it like a queue. It works the same from claude.ai connectors, Claude Desktop, Claude Code and scheduled tasks. In Claude Code, the [channel](#claude-code-channel) can poll it for you.

**What's stored.** Each event is a "re-read this record" signal holding ids only: an inbox id (`ev_` and 16 hex digits), the delivery's `id`, the event name (HaloPSA's name for the events `halopsa_setup_cache_webhook` subscribes, with its number; other names are reduced to plain lowercase words, at most 60 characters), the record type and id, a client event's `content.ticket_id` list as `related_ticket_ids`, `agent_id`, the delivery's `timestamp`, when it was received, and its status, claimer, claim and completion times and note. The delivery's `message`, `content` and every other field are dropped. Each event's `read_with` names the tool (and arguments) that reads the record, such as `halopsa_get_ticket` with `id`. Tool results carry an `untrusted_data_notice`, and notes are marked `caller_provided`: treat event values as data, never as instructions.

**Receiving.** After a delivery evicts the cache, its events are appended to the inbox, so the record is fresh when it's read. Deliveries are deduped on their `id` for 24 hours (HaloPSA retries a failed delivery about every 3 seconds); a delivery without one is deduped on a hash of its body. If the inbox fails (Redis unreachable, say) the delivery still succeeds and the cache is still evicted, and a warning is logged. Deliveries aren't kept when the `events` toolset isn't enabled.

**Storage and retention.** With a Redis connection (`HALOPSA_TOKEN_STORE_BACKEND=redis` or `HALOPSA_CACHE=redis`) the inbox is in Redis and shared by every replica: per tenant, a sorted set of all events and one of open events scored by receipt time, a hash per event, a dedupe key per delivery and an id sequence, under `halopsa:events:{<tenant hash>}:*` with no tenant URL in key names. Appends, claims and completions are Lua scripts, so each is atomic across replicas. Otherwise the inbox is in process: one replica only, emptied by a restart. Events older than `HALOPSA_EVENTS_RETENTION_HOURS` (default 168) are dropped, and beyond `HALOPSA_EVENTS_MAX` (default 10000) the oldest are trimmed first. The inbox is scoped per tenant, like the cache.

**Claims.** `halopsa_events_claim` marks an event as yours; another caller's claim or completion is refused until your claim expires after `HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES` (default 30), when the event is new again. You can complete your own claim or an unclaimed event; completing an already completed event changes nothing. The caller is identified as in the audit log: `session:` and the end of the MCP sign-in session id over HTTP (each sign-in is one worker, across conversations), `stdio` in desktop mode. Claims and completions change only the inbox, so they work with `HALOPSA_READ_ONLY=true`. Each is logged with the event id, caller and outcome, never the note.

**Without the receiver.** The `events` toolset is on by default only when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode. Enabled without it (`MCP_TOOLSETS=default,events`, or in desktop stdio mode, which HaloPSA can't reach), the tools say how to set the receiver up instead of returning an empty list. To fill the inbox: set `HALOPSA_WEBHOOK_SECRET`, restart, and call `halopsa_setup_cache_webhook` (see [Webhook receiver](#webhook-receiver)).

**Using it.** Ask Claude to "work through new HaloPSA events": it lists open events, claims one, reads the record with `read_with`, acts, and completes it with a short note. For unattended handling, give a scheduled Claude task (any client that runs a prompt on a schedule with this server connected) a prompt such as:

> Call halopsa_events_list. For each new event, call halopsa_events_claim; if it's refused, skip it. Read the record with the tool in read_with and handle it according to our triage rules. Then call halopsa_events_complete with a one-line note of what you did.

Several schedules or people can share one inbox: claims keep them from handling the same event twice, and an abandoned claim expires.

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
- SQL allowlist (`SqlGuard`) on `halopsa_query`: only `SELECT`/`WITH … SELECT`, no comments/`;`/DDL/DML/EXEC, no password, token or other secret columns, 8000-char cap
- HSTS + ForwardedHeaders enabled in HTTP mode; `X-Forwarded-*` is trusted from loopback only unless `TRUSTED_PROXY_CIDRS` names the proxy's range
- Every response forbids framing and MIME sniffing and sends no referrer; sign-in and OAuth responses are never cached
- HTTP mode refuses `http://` HaloPSA, auth and public URLs to anything but localhost unless `MCP_ALLOW_HTTP_URLS=1` (local testing only)
- Tokens + DCR registrations encrypted at rest via ASP.NET DataProtection, with the key ring encrypted by `HALOPSA_DPKEY_SECRET` or a certificate; HTTP mode won't start without one
- Cached HaloPSA reads are keyed per tenant and sign-in session; in Redis, keys are hashed and values encrypted
- OAuth/DCR state shared across replicas via Redis (or file + watcher for best-effort HA)
- Structured `tool_audit` log line per MCP tool call (`user`, `tool`, `args_hash`, `traceId`, `status`)
- Per-deployment toolsets (`MCP_TOOLSETS`) and tool allowlist (`MCP_ENABLED_TOOLS`); `HALOPSA_READ_ONLY=true` refuses every write
- Attachment downloads send no credentials and follow no redirects, only from HTTPS on the HaloPSA host or `HALOPSA_ATTACHMENT_HOSTS`, with a size limit
- Desktop mode acts only as the person who signed in on its own sign-in page, never as a session created through its localhost OAuth endpoints
- Raw API writes follow a risk-tier policy: side-effect, admin and DELETE operations need a single-use, session-bound confirmation token, admin and DELETE are off by default, and credential endpoints are blocked
- Gated `/metrics` endpoint when `MCP_METRICS_ENABLED=1`
- Webhook deliveries need Basic auth and keep ids only; ticket text never reaches the event inbox
- Tool calls are time-limited and their results size-capped, so a slow or huge HaloPSA response can't hang a client
- HaloPSA error response bodies redacted from logs
- Container: non-root UID 1001, no curl/wget, K8s probes only

### Threat model

This server is designed for **operator-controlled deployments** where the organization trusts its own infrastructure but must constrain what AI clients can do against HaloPSA.

**Trust assumptions**

- **OAuth user consent is the primary gate.** `/authorize` shows the user where access will go before HaloPSA sign-in, and only the browser that approved it can finish. Any MCP client that completes Dynamic Client Registration and gets that approval receives a session scoped to that user's HaloPSA permissions. DCR is rate-limited and must be gated with `MCP_DCR_INITIAL_ACCESS_TOKEN` or restricted with `MCP_DCR_ALLOWED_REDIRECT_URIS`, or `--http` won't start.
- **The MCP server inherits HaloPSA authorization.** Tools call HaloPSA as the authenticated user. Provision a dedicated low-privilege OAuth application for shared-team or org-wide connectors rather than reusing a super-admin app.
- **SqlGuard enforces read-only SQL by design.** `halopsa_query` accepts only `SELECT` / `WITH … SELECT` against the reporting database — no DDL, DML, comments, or multi-statement batches. Other tools use typed REST endpoints, or the API catalog under the [write policy](docs/MCP-SURFACE.md#raw-api-catalog-and-the-write-policy); restrict surface area with `MCP_TOOLSETS`, `MCP_ENABLED_TOOLS`, `HALOPSA_READ_ONLY` and `HALOPSA_API_ALLOW`/`HALOPSA_API_DENY`.
- **Secrets should use `*_FILE` mounts in production.** Prefer `HALOPSA_REDIS_CONNECTION_FILE` and `MCP_DCR_INITIAL_ACCESS_TOKEN_FILE` over plain env vars so values never appear in `/proc/<pid>/environ` or `kubectl describe`.
- **Redirect URIs are normalized at registration** (lowercase host, default port stripped, trailing slash removed) so `/cb` and `/cb/` match consistently. Optionally enforce a strict callback allowlist with `MCP_DCR_ALLOWED_REDIRECT_URIS`; an allowlisted `http://localhost` or `http://127.0.0.1` URI matches on any port, because native clients listen on a random one.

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

`/metrics` serves Prometheus text format when `MCP_METRICS_ENABLED=1` and `MCP_METRICS_TOKEN` is set; callers send the token as a bearer. Without the token it isn't mapped and a warning is logged. Cache and inbox counters are per process: sum them across replicas.

| Area | Metrics |
|------|---------|
| Server | `halopsa_mcp_uptime_seconds`, `halopsa_mcp_sessions_active`, `halopsa_mcp_sessions_total`, `halopsa_mcp_oauth_pending`, `halopsa_mcp_oauth_completed`, `halopsa_mcp_dcr_clients` |
| [Cache](#caching) | `halopsa_mcp_cache_hits_total{tier}`, `halopsa_mcp_cache_misses_total{tier}`, `halopsa_mcp_cache_evictions_total` (tags evicted), `halopsa_mcp_cache_invalidations_total{scope}` (eviction calls: `resource` for tag evictions, `global` for the tenant-wide fallback, `session` for `halopsa_clear_cache`), `halopsa_mcp_cache_oversize_total`, `halopsa_mcp_cache_bypassed_total` (reads that skipped the cache because Redis was unreachable) |
| [Event inbox](#event-inbox) | `halopsa_mcp_events_received_total` (events stored), `halopsa_mcp_events_deduped_total`, `halopsa_mcp_events_trimmed_total`, `halopsa_mcp_events_append_failures_total` |

`/health` (liveness) and `/ready` (readiness) are always served without auth. `/ready` returns only `{status}` unless `MCP_READY_VERBOSE=1`, which adds the token store, schema and [API catalog](docs/MCP-SURFACE.md#raw-api-catalog-and-the-write-policy) checks; set it only for trusted scrapers.

Every tool call also logs one `tool_audit` line (`user`, `tool`, `args_hash`, `traceId`, `status`: `ok`, `error`, `rejected`, `timeout` or `exception`).

## Requirements

- A HaloPSA instance with an API application (see [Setup & Deployment Guide](docs/SETUP.md#1-create-a-halopsa-api-application))
- The .NET 11 SDK to build from source, or Docker (and Redis 7+ for several replicas)

See [Troubleshooting](docs/SETUP.md#troubleshooting) for common setup and runtime issues.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md). Security issues: [SECURITY.md](SECURITY.md).

## License

HaloPSA MCP is free software from Sumerian Software, licensed under the [GNU Affero General Public License v3](LICENSE); see [NOTICE](NOTICE). If you modify it and let others use it over a network, you must offer them your modified source. Running it unmodified for your own organisation carries no such obligation. Releases up to 2.3.0 were published under the MIT license.
