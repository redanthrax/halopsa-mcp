# HaloPSA MCP Server

[![CI](https://github.com/redanthrax/halopsa-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/redanthrax/halopsa-mcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

An open-ended, AI-provider-agnostic [MCP](https://modelcontextprotocol.io/) server and automation backbone for [HaloPSA](https://halopsa.com/). Connect **Claude**, **ChatGPT**, **GitHub Copilot**, **Microsoft 365 Copilot**, **Gemini**, or any MCP client or external skill runner to read and operate HaloPSA as the signed-in agent, capture recurring ticket knowledge into **Ticket Playbooks**, and trigger external skills or human-approved workflows across your entire MSP stack.

> **Disclaimer:** This is an independent open-source project. It is not affiliated with, endorsed by, or supported by HaloPSA or NinjaOne.

Upgrading from 1.x? Read the [2.0 migration guide](docs/MIGRATION-2.0.md). Release history is in [CHANGELOG.md](CHANGELOG.md). Docker images are published as semver tags on [Docker Hub](https://hub.docker.com/r/redanthrax/halopsa-mcp) (`redanthrax/halopsa-mcp:<version>`; there's no `latest` tag).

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

### 4. Complete HaloPSA MCP Surface — Typed Tools, Reporting SQL & Full OpenAPI Catalog
- **Typed tools built for HaloPSA's real write quirks:** Full ticket, CRM, asset, time, KB, sales, and billing coverage with built-in safeguards — never sends surprise emails, preserves explicit statuses with post-write read-back, converts attachments to data URIs, and surfaces mandatory outcome fields.
- **Read-only SQL & instance-derived OpenAPI:** Run guarded read-only `SELECT` queries against the HaloPSA reporting database (`halopsa_query`) and access every HaloPSA REST endpoint via the instance's own OpenAPI catalog under a risk-tier write policy (`halopsa_api_invoke`).
- **Full modern MCP protocol support:** 9 built-in prompts (`triage_ticket`, `triage_inbox`, `review_proposals`, `draft_reply`, `handoff_summary`, `my_queue`, `client_health_check`, `draft_kb_article`, `capture_playbook`), live resources & URI templates (`halopsa://tickets/{id}`, `halopsa://playbooks/catalog`, `halopsa://triggers/routes`, `halopsa://events/inbox`, `halopsa://workflow/proposals`, `halopsa://schema/...`), argument completions, webhook-driven resource subscriptions, progress notifications, and form elicitation.

---

## Additional capabilities

- **Per-agent OAuth 2.1 + PKCE:** Every interactive MCP tool call runs as the signed-in HaloPSA agent with that agent's exact permissions (with optional DCR gating and redirect allowlists for multi-user HTTP deployments).
- **One binary, three deployment modes:** Run as desktop **stdio** (with a local sign-in page), self-hosted **Docker HTTP**, or multi-replica **Kubernetes** using the included [Helm chart](#helm) (non-root, read-only rootfs, NetworkPolicy, HSTS).
- **Webhook-evicted read caching:** In-process or shared Redis read cache (`reference`, `entity`, and `list` tiers) automatically evicted by HaloPSA webhooks.
- **Shared [event inbox](#event-inbox) & [Claude Code channel](#claude-code-channel):** Durable HaloPSA webhook inbox with claim/complete coordination for any MCP client or scheduled task, plus optional real-time event push into Claude Code via `--channel`.
- **Modular toolsets & defense in depth:** Scope exposed capabilities with `MCP_TOOLSETS` and `MCP_ENABLED_TOOLS`, enforce `HALOPSA_READ_ONLY` and API allow/deny rules, redact secrets from outputs, and export Bearer-authenticated Prometheus `/metrics`.

## Contents

- [Hero capabilities](#hero-capabilities)
- [Additional capabilities](#additional-capabilities)
- [Quick start](#quick-start)
- [Tools and toolsets](#tools-and-toolsets)
- [Ticket Playbooks](#ticket-playbooks)
- [Open Automation Backbone](#open-automation-backbone)
- [Workflow worker](#workflow-worker)
- [Raw API catalog and the write policy](#raw-api-catalog-and-the-write-policy)
- [Caching](#caching)
- [Webhook receiver](#webhook-receiver)
- [Event inbox](#event-inbox)
- [Claude Code channel](#claude-code-channel)
- [MCP protocol and limits](#mcp-protocol-and-limits)
- [Configuration reference](#configuration-reference)
- [Helm](#helm)
- [Security](#security)
- [Metrics](#metrics)
- [Troubleshooting](#troubleshooting)

## Quick start

| Mode | Audience | Command | Transport | Auth surface |
|------|----------|---------|-----------|--------------|
| **Desktop (stdio)**, the default | Desktop MCP client on your machine | `dotnet run` | stdin/stdout, plus a background sign-in page on `:3000` | One user, one HaloPSA tenant |
| **HTTP with Docker** | Self-hosted, single host | `dotnet run -- --http` | Streamable HTTP on `:3000` | DCR optional; bind to localhost or a trusted LAN |
| **HTTP on Kubernetes** | Internet-exposed, multi-user | the image, via the [Helm chart](#helm) | Streamable HTTP behind ingress and TLS | DCR gated, NetworkPolicy, HSTS, read-only root filesystem |

The same image or binary serves all three; only environment variables and the surrounding infrastructure change. `--channel` runs the separate [Claude Code channel](#claude-code-channel) mode.

### 1. Create a HaloPSA API application

Create an API application in HaloPSA before configuring the MCP server.

#### Recommended: Authorisation Code (Native Application)

This is the recommended setup — uses OAuth 2.1 Authorization Code + PKCE with no client secret.

1. Go to **Configuration → Integrations → HaloPSA API → Applications → New**
2. Set **Authentication Method** to **Authorisation Code (Native Application)**
3. Set **Login Redirect URL** to `http://localhost:3000/callback` (add additional URLs for production, e.g. `https://mcp.example.com/callback`)
4. Enable **Allow Agent Logins**
5. Leave **Client Secret** blank
6. Save and copy the **Client ID**

#### Alternative: Client ID and Secret (Services)

Use this if your HaloPSA instance requires confidential clients or you need machine-to-machine access without user login.

1. Go to **Configuration → Integrations → HaloPSA API → Applications → New**
2. Set **Authentication Method** to **Client ID and Secret (Services)**
3. Set **Login Redirect URL** to `http://localhost:3000/callback`
4. Enable **Allow Agent Logins**
5. Save and copy both the **Client ID** and **Client Secret**
6. Add `HALOPSA_CLIENT_SECRET=your-secret` to your `.env` file

> **Note:** Do not use **Implicit Flow (Single Page Application)** — it is deprecated in OAuth 2.1 and less secure than Authorization Code + PKCE.

### 2. Desktop (stdio)

1. Create `.env` (copy `.env.example`):
   ```bash
   HALOPSA_URL=https://yourcompany.halopsa.com
   HALOPSA_CLIENT_ID=your-client-id
   HALOPSA_TOKEN_STORE=./data/tokens.json
   HALOPSA_DPKEY_DIR=./data/dp-keys
   AUTH_BASE_URL=http://localhost:3000
   LOG_FORMAT=text
   ```

2. Build:
   ```bash
   dotnet build
   ```

3. Configure your MCP host's stdio entry (example config shape):

   > The host's `env` block does not pass through `wsl.exe`. Put env vars in `.env`.

   **WSL (recommended):**
   ```json
   {
     "mcpServers": {
       "halopsa": {
         "command": "wsl.exe",
         "args": [
           "--distribution", "Ubuntu",
           "bash", "-c",
           "cd /path/to/halopsa-mcp && exec ./bin/Debug/net11.0/HaloPsaMcp"
         ]
       }
     }
   }
   ```

   **macOS (Docker, e.g. Claude Desktop):** no local .NET SDK needed; `scripts/local-mcp.sh` builds the working tree into an image and runs it. Desktop apps start servers with a minimal `PATH`, so include Docker's directory:
   ```json
   {
     "mcpServers": {
       "halopsa": {
         "command": "/path/to/halopsa-mcp/scripts/local-mcp.sh",
         "env": { "PATH": "/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin" }
       }
     }
   }
   ```
   Put `HALOPSA_URL`, `HALOPSA_CLIENT_ID` and, if port 3000 is taken, `HTTP_PORT` in `.env`; the sign-in page is `http://localhost:<port>/login`. Clients that start several instances (Claude Desktop does) share one sign-in.

   **Native Windows:**
   ```json
   {
     "mcpServers": {
       "halopsa": {
         "command": "dotnet",
         "args": ["run", "--project", "C:\\path\\to\\halopsa-mcp"]
       }
     }
   }
   ```

4. Restart your MCP host.

5. On first connect, if you are not signed in, the MCP server **opens the login page in your browser** and sends **server instructions** to the host to prompt sign-in. Complete HaloPSA sign-in, then retry in the host — no restart needed. Set `HALOPSA_AUTO_OPEN_LOGIN=0` to disable auto-open.

### 3. HTTP with Docker

The shipped `docker-compose.yml` runs the image with hardened defaults: non-root UID 1001, `read_only: true`, `cap_drop: ALL`, `no-new-privileges`, tmpfs `/tmp`, and a single `./data` bind mount for tokens + DataProtection keys.

```bash
cp .env.example .env   # fill in HALOPSA_URL + HALOPSA_CLIENT_ID
docker compose up -d
```

For a one-shot run without compose:
```bash
docker run -d \
  --name halopsa-mcp \
  --user 1001:1001 \
  --read-only --tmpfs /tmp \
  --cap-drop ALL --security-opt no-new-privileges:true \
  -p 3000:3000 \
  -v ./data:/app/data \
  -e HALOPSA_URL=https://yourcompany.halopsa.com \
  -e HALOPSA_CLIENT_ID=your-client-id \
  -e AUTH_BASE_URL=https://mcp.example.com \
  -e HALOPSA_DPKEY_DIR=/app/data/dp-keys \
  -e MCP_DCR_INITIAL_ACCESS_TOKEN="$(openssl rand -hex 32)" \
  redanthrax/halopsa-mcp:<version>
```

> Pin to a specific semver tag from [GitHub Releases](https://github.com/redanthrax/halopsa-mcp/releases) or use `image.digest` in Kubernetes.

HTTP mode refuses to start with open client registration: set `MCP_DCR_INITIAL_ACCESS_TOKEN` (clients then need it to register) or `MCP_DCR_ALLOWED_REDIRECT_URIS`. Point MCP clients at `${AUTH_BASE_URL}/mcp`; they discover the OAuth endpoints from there. Add `${AUTH_BASE_URL}/callback` to the HaloPSA API application's login redirect URLs.

If you expose this to the public internet, front it with a TLS-terminating reverse proxy (Caddy, Traefik, nginx). For Claude.ai org connectors, leave `MCP_DCR_INITIAL_ACCESS_TOKEN` unset (or set `MCP_ALLOW_OPEN_DCR=1`), set `MCP_DCR_ALLOWED_REDIRECT_URIS` to the Claude callbacks, and configure `MCP_CORS_ALLOWED_ORIGINS` — see `helm/halopsa-mcp/values-claude-connector.example.yaml`.

For Kubernetes, see [Helm](#helm).

## Tools and toolsets

Tools are grouped into toolsets. `MCP_TOOLSETS` picks the toolsets a deployment offers (default `core,api,tickets,crm,assets,time,kb,reporting`, plus `events` when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode and `workflow` when the workflow worker runs); `sales` and `billing` are opt-in, e.g. `MCP_TOOLSETS=default,billing`, or `all`. `MCP_ENABLED_TOOLS` narrows that further to the listed tools. An unknown toolset, an unknown tool name (including a removed one) or a tool whose toolset isn't enabled stops the server at startup. Tools outside the selection aren't listed and refuse calls.

Parameters are snake_case. The letters after each tool are its MCP annotations, taken from the code: **R** read-only (`readOnlyHint`), **D** destructive (`destructiveHint`), **I** idempotent (`idempotentHint`), **O** open world (`openWorldHint`: it calls HaloPSA rather than local data). **W** marks tools that change HaloPSA, which `HALOPSA_READ_ONLY=true` refuses. Tools with neither R nor W change only server-side state: the cache, the event inbox or a workflow proposal.

### Write semantics

The ticket tools build in how HaloPSA really behaves:

- **No email unless asked.** `halopsa_add_action` always sends `sendemail:false` unless you pass `send_email=true` or `email_to`; `hiddenfromuser` alone doesn't stop an outcome's email. `halopsa_create_ticket` sends `sendack:false` unless `send_email=true`.
- **Tenant rules run.** `dont_do_rules` is never sent, so the tenant's rules apply to every write.
- **Status is always explicit.** `halopsa_add_action` always sends `new_status`: the ticket's current status unless you pass `new_status_id`. An outcome's default status (such as a waiting status that pauses the SLA and auto-closes the ticket) never applies on its own, and a note on a closed ticket keeps it closed.
- **Status changes are read back.** Close or reopen with the closing or reopening outcome plus `new_status_id`. HaloPSA silently drops a status the ticket's workflow step doesn't allow, so the ticket is read back and the result reports `status.applied=false` instead of success. `halopsa_update_ticket` reads the ticket back too and lists fields HaloPSA saved differently (`not_applied`); `halopsa_create_ticket` does the same with the saved ticket it returns.
- **Attachments are data URIs.** Files go to HaloPSA as `data:<type>;base64,…`; plain base64, which HaloPSA silently drops, is converted first.
- **Paging and filters.** Every list tool takes `limit` (1-500) and returns `count`, `more_available` (with a `hint`) and the rows under a named key. Lists page with `pageinate=true`, `page_no` and `page_size` (at most 100), stop at the first short page, are cut to `limit` even when HaloPSA ignores the paging, and drop rows that don't match a filter HaloPSA ignored (`dropped_by_recheck`). HaloPSA ignores `user_id` on assets, so `halopsa_list_assets` narrows by the user's name and checks each asset's users.
- **Bad arguments are named.** A missing required argument or one of the wrong JSON type is refused before anything reaches HaloPSA, as `Invalid request: id is required.` or `Invalid request: limit must be an integer.` (numbers sent as strings are accepted).
- **HaloPSA's reason is shown.** When HaloPSA refuses a request with a 4xx, the error includes its message (for example `POST /api/Actions failed (400): Resolution Category is mandatory`), cleaned, with secret-like values masked and cut to 300 characters. A 403 without a message says it's a permission problem: `GET /api/Opportunities failed (403): your HaloPSA account isn't allowed to do this (check the agent's role or the API application's permissions).` 5xx bodies, HTML and stack traces are never shown.
- **Outcome fields.** An outcome's form can mark fields mandatory, but HaloPSA's API doesn't always enforce that, so `halopsa_add_action` sends only what you pass. When HaloPSA refuses an action for a mandatory field, the error lists the fields the outcome marks mandatory and their parameters (outcome definitions are cached as reference data).
- **No blind retries.** Writes are never retried. HaloPSA can create a user while answering with an error, so `halopsa_create_user` reads the client's users back and reports what exists.
- **Read-only mode.** With `HALOPSA_READ_ONLY=true` every tool marked W refuses, as do `halopsa_api_invoke` and `halopsa_setup_cache_webhook` with `confirm=true`. Claiming and completing [inbox events](#event-inbox) still work: they change only the inbox, not HaloPSA.

### core

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_setup` | R I | **Desktop stdio.** Local setup checks, session status, login URL and next steps. |
| `halopsa_auth_status` | R I O | Authentication status, the signed-in agent, this server's login URL and the cache webhook's state. Call first. |
| `halopsa_whoami` | R I O | The access token's identity claims and scopes; `probe_permissions=true` also probes endpoints (including sales, quotes, projects, timesheets and feedback) and reports allow/deny per capability. |
| `halopsa_clear_cache` | I | Clear the caller's cached reads. Not listed when `HALOPSA_CACHE=off`. |
| `halopsa_setup_cache_webhook` | W I O | Check, create or repair the HaloPSA webhook that evicts the read cache. Previews unless `confirm=true`. |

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
| `halopsa_create_ticket` | W O | Create a ticket: `summary`, `details`, client/site/user, agent/team, `ticket_type_id`, priority, `category_1`..`category_4` (text), `impact`, `urgency`, `custom_fields`, `attachments`, `send_email`. |
| `halopsa_update_ticket` | W I O | Change the fields you pass; reads the ticket back. Status changes go through `halopsa_add_action`. |
| `halopsa_list_actions` | R I O | A ticket's actions, with each one's old and new status; `limit` up to 500 (default 20). |
| `halopsa_add_action` | W O | Note, time, status change, email or files on a ticket: `ticket_id`, `outcome_id`, `note`, `time_taken`, `new_status_id`, `hidden_from_user`, `send_email`, `email_to`, `attachments`, plus the outcome's fields: `category_1`..`category_4` (`new_category1..4`, text) and `fields` for other action fields (checked against HaloPSA's Actions schema). Only what you pass is sent. |
| `halopsa_get_outcome` | R I O | An outcome's default status and email, and its action fields with which its form marks mandatory (`mandatory_on_form`; not always enforced by the API) and the `halopsa_add_action` parameter for each. |
| `halopsa_list_lookups` | R I O | Values by `kind`: `status` (with auto-close and SLA-hold settings), `ticket_type`/`request_type`, `outcome` (with default status and email), `category` (`list` 1-4), `priority` (per SLA), `impact`, `urgency`, `team`, or `lookup` by `lookup_id`. |
| `halopsa_get_ticket_type` | R I O | A ticket type's agent form: fields, which the form marks mandatory (`mandatory_on_form`), the `halopsa_create_ticket` parameter for each, choice values, expanded field groups and category restrictions. |
| `halopsa_list_attachments` | R I O | A ticket's attachments; rows for other tickets are dropped. |
| `halopsa_upload_attachment` | W O | Attach a file (base64 or data URI) to a ticket; hidden from the end user unless `visible_to_user=true`. |
| `halopsa_download_attachment` | R I O | Download an attachment through HaloPSA's short-lived link (no credentials, HTTPS on the HaloPSA host or `HALOPSA_ATTACHMENT_HOSTS`, no redirects, `HALOPSA_ATTACHMENT_MAX_BYTES`). Images return as images and other files as embedded resources up to the inline limits (`HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES`, `HALOPSA_ATTACHMENT_INLINE_BYTES`), larger ones as name, type and size only; text returns as text. |
| `halopsa_link_tickets` | W I O | Link a child/duplicate ticket to a parent ticket (`parent_id`), then read the child ticket back to confirm. |
| `halopsa_list_slas` | R I O | SLA definitions (`/SLA`, reference-cached; also in `reporting`). |

### crm

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_clients` | R I O | Clients; `search`, `include_inactive`, `limit`. |
| `halopsa_get_client` | R I O | One client. |
| `halopsa_list_sites` | R I O | A client's sites; `limit`. |
| `halopsa_list_users` | R I O | End users by `client_id`, `site_id` or `search`. |
| `halopsa_get_user` | R I O | One end user with roles; without `id`, whoever is signed in (`/Agent/me`, or `/Users/me` for an end user): a compact identity labelled by `identity` with the names of the granted permissions; `include_claims=true` adds the raw claims list. |
| `halopsa_create_user` | W O | Create an end user for a client; refuses a duplicate email and confirms by reading back. |
| `halopsa_update_user` | W I O | Update an existing end user by ID; only fields you pass are sent. |
| `halopsa_list_agents` | R I O | Agents; `search`, `limit`. |
| `halopsa_list_contracts` | R I O | Client contracts with budget and usage hours; `client_id`, `search`, `limit`. |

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
| `halopsa_get_timesheet` | R I O | A timesheet day with its entries, by `id` or by `agent_id` and `date`; id=0 means none exists for that date. |
| `halopsa_create_timesheet` | W O | Create a timesheet day for an agent (`agent_id`, `date`, optional `start_time`, `end_time`, `utc_offset`). |
| `halopsa_update_timesheet` | W I O | Shift times, or submit, approve, reject or revert a timesheet. |
| `halopsa_list_timesheet_events` | R I O | Time entries for a UTC date range (`start_date`, `end_date`, optional `agent_id`). |
| `halopsa_upsert_timesheet_event` | W O | Create (`id=0`) or update a time entry (`ticket_id`, `agent_id`, `start_date`, `end_date`, `time_taken`, `note`, `subject`, `client_id`, `site_id`). |
| `halopsa_delete_timesheet_event` | W D I O | Delete a time entry. |
| `halopsa_list_appointments` | R I O | Appointments by `agent_id` and a UTC date range; `limit`. |
| `halopsa_create_appointment` | W O | Create an appointment (ISO 8601 UTC `start_date`/`end_date`, `subject`; defaults `agent_id` to the signed-in agent). |
| `halopsa_update_appointment` | W I O | Update an existing appointment by ID; only fields you pass are sent. |
| `halopsa_delete_appointment` | W D I O | Delete an appointment by ID. |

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

### sales (opt-in)

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_projects` | R I O | Projects from the reporting database (`client_id`, `search`, `open_only`, `limit`). |
| `halopsa_list_opportunities` | R I O | Sales opportunities by `client_id` or `search`; `limit`. `details` is an excerpt. |
| `halopsa_list_quotes` | R I O | Quotes by `client_id`, `ticket_id`, `open_only` or `search` (also in `billing`). |
| `halopsa_get_quote` | R I O | One quote with its lines (also in `billing`). |

### billing (opt-in, read-only)

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_list_invoices` | R I O | Invoices by `client_id`, `ticket_id`, invoice date range or `search`. |
| `halopsa_list_recurring_invoices` | R I O | Recurring invoices by `client_id`, `contract_id`, `search` or `include_inactive`. |
| `halopsa_get_invoice` | R I O | One invoice with its lines. |
| `halopsa_list_items` | R I O | Item catalogue with prices; `search`, `recurring_only`. |
| `halopsa_list_quotes`, `halopsa_get_quote` | R I O | As in `sales`. |

### events (default with the webhook receiver)

On by default when `HALOPSA_WEBHOOK_SECRET` is set in HTTP mode; otherwise add it with `MCP_TOOLSETS=default,events`. See [Event inbox](#event-inbox).

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_events_list` | R I | Inbox events, oldest first: `since` (ISO 8601), `type` (`ticket`, `client`, `site`, `user`, `asset`, `ticket_type`, `unknown`), `status` (`new`, `claimed`, `completed`, `open` = new and claimed, the default, or `all`), `limit` (1-200, default 50). |
| `halopsa_events_claim` | I | Claim an event (`id`). Refused while someone else holds an unexpired claim; claiming your own renews it. |
| `halopsa_events_complete` | I | Mark an event handled (`id`, optional `note` up to 500 characters). Your own claim or an unclaimed event only. |

### workflow (default with the workflow worker or standalone proposal engine)

On by default when `HALOPSA_WORKFLOW_ENABLED=true` or `HALOPSA_PROPOSALS_ENABLED=true` in HTTP mode; enabled without either, the tools report that the proposal engine isn't running.

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_workflow_proposals_list` | R I | Proposals, newest first: `status` (`pending`, the default, `executing`, `executed`, `rejected`, `expired`, `failed` or `all`), `ticket_id`, `limit` (1-100, default 25). Each has its changes, private note, draft reply (never sent), reasoning and `content_hash`. |
| `halopsa_workflow_proposal_create` | W I O | Submit a proposal for a ticket from any external runner or MCP client: validates `category_1..4` and `team` against HaloPSA, stores the pending proposal, and posts a private non-emailing `WF-XXXXXX` approval note (`event_id` for idempotency). |
| `halopsa_workflow_proposal_approve` | W I O | Apply a pending proposal (`id` or code, optional `content_hash`) once, as the service agent, through the write policy; never emails. |
| `halopsa_workflow_proposal_reject` | I | Reject a pending proposal (`id` or code, optional `reason` up to 300 characters). Changes only the proposal record. |

### triggers (default when `HALOPSA_TRIGGERS_FILE` is set)

On by default when `HALOPSA_TRIGGERS_FILE` is configured in HTTP mode; otherwise add it with `MCP_TOOLSETS=default,triggers`. See [Open Backbone](docs/INTEROP-SPEC.md).

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_triggers_list` | R I | List configured event and 5-field cron triggers (secrets redacted, with next UTC run time for schedules). |
| `halopsa_trigger_fire` | W O | Preview (`dry_run=true`, default) or manually dispatch (`dry_run=false`) a named trigger's CloudEvents 1.0 webhook. |

### playbooks (default when `HALOPSA_PLAYBOOKS_ENABLED=true`)

On by default when **Ticket Playbooks** (`HALOPSA_PLAYBOOKS_ENABLED=true` + PostgreSQL + an AI provider API key) is enabled in HTTP mode. Categorizes recurring ticket issues, solutions, and custom MSP-defined procedures (`solution`, `procedure`, `investigation`, `dispatch`, `scheduling`, or any custom kind in `HALOPSA_PLAYBOOKS_CONFIG_FILE`), counts repeated matches in PostgreSQL, proactively prompts techs/managers to capture repeatable processes (such as quarantine release checks or adding a user to a shared mailbox), and automatically applies each playbook's configured action (`private_note`, `proposal`, `trigger`, or `suggest_only`) once `match_count >= min_count` (default `3`) or when `status="pinned"`. See [docs/playbooks.example.json](docs/playbooks.example.json).

| Tool | Annotations | Description |
|------|-------------|-------------|
| `halopsa_playbooks_list` | R I | List Ticket Playbooks stored in PostgreSQL (`kind`, `status`, `min_count`, `client_id`, `search`, `limit`), plus configured kinds and thresholds. |
| `halopsa_playbook_get` | R I | Inspect one Ticket Playbook's full guidance, sample ticket IDs, match count, action mode, tags, and custom JSON metadata. |
| `halopsa_playbook_upsert` | W I O | Create, customize, pin, or disable a Ticket Playbook of any kind (edit guidance, `min_count`, `action_mode`, `trigger_name`, `metadata_json`, or `status`). |
| `halopsa_playbook_delete` | W D I O | Delete a Ticket Playbook by ID (`pb_...`). |
| `halopsa_playbook_match` | R I O | Find matching Ticket Playbooks for a `ticket_id` or free-text `query` via PostgreSQL full-text search (pass `use_ai=true` with `ticket_id` for AI confidence verification). |
| `halopsa_playbooks_learn` | W O | Run on-demand AI Ticket Playbook learning on a single `ticket_id` or backfill recent closed HaloPSA tickets (`dry_run=true` default for backfill). |

### Reporting table relationships

The schema includes helpers for common table relationships:

- **faults.faultid** → **actions.faultid** (ticket actions and updates)
- **faults.faultid** → **timesheet.faultid** (work time logged against tickets)
- **faults.faultid** → **feedback.FBFaultID** (customer satisfaction surveys)
- **faults.Requesttype** → **requesttype.RTid** (request type configurations)

Use `halopsa_get_schema` to see example queries for joining these tables.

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

Both GET and invoke match the path to a catalog operation, refuse anything outside `/api/`, `..`, absolute URLs and writes to `/api/Report*` (use `halopsa_query` or `halopsa_run_report`), and redact secret-like fields in what they return: any property, at any depth, whose name contains password, passwd, passphrase, secret, token, API key, private key, connection string, credential, access key, signing key, encryption key or shared key (ignoring case, spaces and underscores) shows `[redacted]`; nulls, booleans and empty strings are left as they are. Output over about 150,000 characters is trimmed: lists keep their first records, then long text values are cut, with a `truncated` note.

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

**Confirmation.** A call that needs confirmation changes nothing and returns a dry run: the operation, its tier and why, the target record when the path or a single body item has an id (fetched fresh, redacted and trimmed), the validated body and a `confirmation_token`. Show it to the user; to execute, repeat the identical call with `confirm=true` and the token. Tokens last 5 minutes, work once, and are bound to the method, normalised path and query, a hash of the validated body, and the caller's sign-in session, so a token for another body, path or session is refused. They're protected with DataProtection, so any replica sharing the key ring verifies them; redeemed tokens are recorded in Redis when a Redis connection is configured (so a token can't run once per replica) and in process otherwise. `confirm=false` returns a dry run of any write without executing it.

**Audit.** Besides the `tool_audit` line, every raw API write logs `api_write op=… tier=… record=… outcome=…` with outcome `ok`, `failed:<status>`, `confirmation_pending`, `dry_run` or `rejected` (with a reason), and refused reads log `api_read … outcome=rejected`. Bodies are never logged.

**Cache.** A write through `halopsa_api_invoke` evicts its own resource's cached reads and those of the resources it depends on (see [Caching](#caching)), and logs `api_write_cache op=… scope=… resources=…` with scope `resource` or `global`. Only when its resource can't be determined does it evict every `entity`, `list` and `sql` entry for the tenant plus the caller's cached reads.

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
2. Sign in and call `halopsa_setup_cache_webhook`. It previews the webhook for this server, then creates or repairs it when called with `confirm=true`, adding any missing events to an existing one. This needs the `admin:webhooks` permission on the HaloPSA API application (sign in again after enabling it) and an agent allowed to manage webhooks. `halopsa_auth_status` reports the webhook's state, or why it can't be set up, under `cache_webhook`.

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
- **Management & backfill:** Use the [`playbooks` toolset](#playbooks-default-when-halopsa_playbooks_enabledtrue), `halopsa://playbooks/catalog`, and `halopsa_playbooks_learn` (supports both single-ticket learning and closed-ticket historical backfill with `dry_run=true` by default). Settings live in the [configuration reference](#configuration-reference) under *Ticket Playbooks* and in [Helm](#helm) under `halopsa.postgres.*` / `halopsa.playbooks.*`.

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

The settings are in the [configuration reference](#configuration-reference) under *Workflow worker*. With `HALOPSA_WORKFLOW_ENABLED=true`, a missing or invalid setting or rule (the API key included) stops the server at startup with every problem listed.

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

- **On the ticket:** an agent adds a private note whose only text is `approve WF-ABC234` (or `reject WF-ABC234` with an optional reason). The next ticket event triggers the worker to read the ticket's actions and act on the reply. A reply counts only when it's a private (hidden) note, newer than the proposal's note, by an agent (`who_agentid`) other than the worker's own service agent, and, when `HALOPSA_WORKFLOW_APPROVERS` is set, by one of those agents. Replies by end users, visible notes and notes with other text around the command are ignored. The approver is recorded as `agent:<id>`.
- **In an MCP client (Claude, Copilot, ChatGPT, etc.):** the `workflow` toolset (on by default when the worker runs): `halopsa_workflow_proposals_list`, `halopsa_workflow_proposal_approve` (`id` or code; pass `content_hash` from the list to bind the approval to what was reviewed) and `halopsa_workflow_proposal_reject` (optional `reason`). The approver is recorded as in the audit log (`mcp:session:…`). The `review_proposals` MCP prompt walks any client through this review flow.

A proposal executes **exactly once**: pending to executing is an atomic change (a Lua script in Redis, a lock in memory), so concurrent approvals across replicas have one winner, and a proposal that reaches executing is never started again, even if applying it fails part-way. Before applying, the server checks the stored content still matches its hash, that the proposal hasn't expired, that the write policy allows `POST /Tickets` and `POST /Actions` (`HALOPSA_READ_ONLY`, `HALOPSA_API_DENY` and `HALOPSA_API_ALLOW` apply; a denied proposal fails with the reason) and that the ticket still exists. It then updates the ticket fields and adds one private, non-emailing action recording the approval and the private note, with the proposed outcome and status. The draft reply is never sent: it stays in the proposal and its note for an agent to copy. Proposals are stored like the event inbox: in Redis under `halopsa:workflow:{<tenant hash>}:*` when a Redis connection is configured, otherwise in process; they're kept for the TTL plus 7 days.

**Safety model.** Ticket text, notes and every tool result are untrusted: they reach the model only inside `<untrusted_data>` blocks (a closing tag inside the data is escaped), and the system prompt, which is fixed operator text plus the rule's prompt, tells the model to treat them as data, never instructions. Model text is HTML-encoded before it goes into a note, so it can't add links or images. Even a fully manipulated run can only propose changes to the triggering ticket, which a person must approve and the write policy must allow; it can never email anyone.

**Costs and limits.** Each run is one or more model API calls billed to the configured provider account. On Anthropic, the fixed system prompt and tool definitions are marked for prompt caching; on OpenAI-compatible providers, cached prompt tokens reported in `prompt_tokens_details.cached_tokens` are counted in `InputTotal` without double-counting. Limits: the per-run token budget and timeout, at most 12 model calls per run, one `propose_changes` per run, `HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY` runs per tenant per day and `HALOPSA_WORKFLOW_CONCURRENCY` runs at once per replica. A refusal, an exhausted budget, a timeout or a truncated response ends the run without a proposal, and the event is completed with a note saying so. Model refusals aren't retried on another model.

**MCP prompts for client-driven triage.** Any MCP client (Claude, GitHub Copilot / VS Code, Microsoft 365 Copilot, ChatGPT) can invoke the server's built-in MCP prompts, automatically filtered to the enabled toolsets:

| Prompt | Required toolsets | Arguments | Purpose |
|--------|-------------------|-----------|---------|
| `triage_ticket` | `tickets` | `ticket_id`, optional `instructions` | Reads the ticket, actions and lookups; applies HaloPSA category rules and untrusted-data framing; proposes changes before writing |
| `triage_inbox` | `events` | optional `type`, `limit` | Walks through open webhook inbox events: list, claim, inspect via `read_with`, recommend triage changes, and complete |
| `review_proposals` | `workflow` | optional `ticket_id` | Lists pending workflow proposals with their `content_hash` and asks for confirmation before approving or rejecting |
| `draft_reply` | `tickets` _(uses `kb` if on)_ | `ticket_id`, optional `tone` | Drafts a customer-ready reply and internal troubleshooting note (citing KB articles when enabled) without sending email |
| `handoff_summary` | `tickets` | `ticket_id` | Produces a concise shift-handoff / escalation summary (impact, timeline, blockers, next action) |
| `my_queue` | `tickets`, `time` | optional `date` | Summarizes the signed-in agent's open tickets, priority hotspots, appointments and timesheet status |
| `client_health_check` | `crm`, `reporting` | `client_id` | Reviews client details, contracts, contract utilisation and open ticket patterns to surface overages or recurring issues |
| `draft_kb_article` | `tickets`, `kb` | `ticket_id` | Turns a resolved ticket into a sanitized KB article draft with customer PII and secrets stripped |
| `capture_playbook` | `playbooks` | optional `ticket_id`, `kind`, `topic` | Turns a ticket investigation or repeatable MSP procedure (e.g. quarantine release check, shared mailbox addition) into a sanitized Ticket Playbook for future tickets |

**MCP Resources, Templates, Completions, Subscriptions, Progress & Elicitation.** Beyond tools and prompts, the server exposes standard MCP capabilities gated by `MCP_TOOLSETS`:

- **Resources & templates (`resources/list`, `resources/templates/list`, `resources/read`):** `halopsa://schema/reference` and `halopsa://schema/erd/{domain}` (`reporting`), `halopsa://events/inbox` (`events`), `halopsa://workflow/proposals` (`workflow`), `halopsa://triggers/routes` (`triggers`), `halopsa://playbooks/catalog` (`playbooks`), `halopsa://lookups/{kind}` and `halopsa://tickets/{id}` (`tickets`), `halopsa://clients/{id}` (`crm`), `halopsa://assets/{id}` (`assets`), and `halopsa://kb/{id}` (`kb`). All entity responses are secret-redacted and size-capped.
- **Argument completions (`completion/complete`):** autocomplete for `halopsa://lookups/{kind}`, `halopsa://schema/erd/{domain}`, `triage_inbox.type`, and `draft_reply.tone`.
- **Resource subscriptions (`resources/subscribe`):** stateful sessions subscribed to `halopsa://events/inbox`, `halopsa://workflow/proposals`, or `halopsa://tickets/{id}` / `clients/{id}` / `assets/{id}` receive `notifications/resources/updated` whenever HaloPSA webhooks or workflow proposals update them.
- **Progress & form elicitation:** multi-step tools (`halopsa_whoami probe_permissions=true`, `halopsa_get_contract_utilisation`, `halopsa_query`, `halopsa_run_report`) emit `notifications/progress` when a `progressToken` is supplied. When a client advertises `elicitation.form`, `halopsa_api_invoke` confirmations and `halopsa_setup_cache_webhook` offer native interactive confirmation prompts (falling back transparently to dry-run tokens/previews on clients without elicitation).

**Logs.** Logs carry event and proposal ids, rule names, outcomes and token counts, never ticket content, prompts, model output or notes. Run, token and proposal counters are listed under [Metrics](#metrics).

## Claude Code channel

Claude Code [channels](https://code.claude.com/docs/en/channels) are a research preview: a local MCP server that declares the `claude/channel` capability can push events into a running Claude Code session. `--channel` mode runs this binary as one on the technician's machine. It signs in to your HTTP deployment like any MCP client, polls the [event inbox](#event-inbox) with `halopsa_events_list`, and sends one `notifications/claude/channel` event per new inbox event. It needs no inbound connectivity and adds no endpoint to the server.

**Requirements.**
- An HTTP deployment with the webhook receiver set up (`HALOPSA_WEBHOOK_SECRET`, then `halopsa_setup_cache_webhook`) and the `events` toolset on.
- Claude Code signed in with a claude.ai account or a Console API key. Channels aren't available on Amazon Bedrock, Google Cloud's Agent Platform or Microsoft Foundry.
- claude.ai Team and Enterprise: an Owner must enable channels under **Organization settings > Claude Code > Channels**, or set `channelsEnabled` to `true` in managed settings. Console organizations that deploy managed settings need `channelsEnabled` too. Pro, Max and Ultra users without an organization skip this.
- An interactive session. Events arrive only while it's open, and Claude Code ignores the development flag below with `-p` or the Agent SDK.

**Setup.**
1. Build the binary (`dotnet build -c Release`), or use `scripts/local-channel.sh`, which runs it in Docker (it builds the working tree, or runs the image in `HALOPSA_MCP_IMAGE`, such as `redanthrax/halopsa-mcp:<version>`).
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

The settings, environment variables of the channel process, are in the [configuration reference](#configuration-reference) under *Claude Code channel*.

Filtered-out events are skipped for good, not held back. The first run starts one minute back, so an existing backlog isn't replayed; after that a cursor in the data dir means a restart neither repeats nor loses events, within the inbox's retention.

**Security.**
- The only sender is your own deployment, reached with your own OAuth sign-in. Nothing listens for events: the loopback listener runs only during sign-in, takes only the OAuth redirect, and is bound to `127.0.0.1` (`HTTP_BIND_ALL=1`, which `scripts/local-channel.sh` sets inside the container, accepts it on every interface).
- Every value is checked again before it's sent: event ids, record ids and agent ids, a known record type, and an event name of plain words. `read_with` is rebuilt locally from the record type and id, so it can only name a read tool. Anything else the server returns is dropped.
- One-way: no reply tool and no `claude/channel/permission` capability, so Claude Code never relays permission prompts through it. Approvals stay at the terminal.
- The channel stays on MCP protocol revision 2025-11-25, because Claude Code doesn't register a channel that negotiates 2026-07-28.
- The data dir is user-only on macOS and Linux, and the sign-in in it is encrypted with DataProtection keys stored beside it.

**Limitations.** The preview's flags and protocol may change. Run one channel per machine: instances share the sign-in and its single-use refresh token, and each session gets its own copy of every event. There's no filter by team or assignment, because events hold ids only. Only events still `new` when polled are sent, so one claimed within the poll interval is skipped.

## MCP protocol and limits

The server uses the official C# SDK (`ModelContextProtocol` 2.4.1) and serves two eras of MCP clients on the same endpoint:

| Client | How it connects | Sessions |
|--------|-----------------|----------|
| [2026-07-28](https://modelcontextprotocol.io/specification/2026-07-28/changelog) and later | No handshake: every request carries its protocol version, client info and capabilities in `_meta`, plus the `MCP-Protocol-Version`, `Mcp-Method` and `Mcp-Name` headers. `server/discover` returns the supported versions, capabilities and session instructions | None: every request is independent, whatever `MCP_HTTP_STATELESS` says |
| 2025-06-18 and 2025-11-25 | `initialize`, then `notifications/initialized` | An `Mcp-Session-Id` session, unless `MCP_HTTP_STATELESS` is on (the default with the Redis token store) |

Both need an OAuth bearer on `/mcp`; without one the server answers `401` with a `WWW-Authenticate` challenge pointing at `/.well-known/oauth-protected-resource`. A 2026-07-28 request with an unsupported version gets `400` and the supported versions, headers that don't match the body get `400` (`HeaderMismatch`), and a 2026-07-28 `GET` or `DELETE` on `/mcp` gets `405`, as the [Streamable HTTP transport](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http) requires. Results and `server/discover` identify the server as `halopsa-mcp` with the release version (`0.0.0-dev` in builds from source). The server doesn't use MCP logging, so it never sends `notifications/message`, with or without a per-request log level. The [Claude Code channel](#claude-code-channel) stays on 2025-11-25 on purpose.

**Limits.** MCP clients cap how much a tool may return and how long it may run, so the server keeps every call inside both:

- **Result size.** Every tool result's text, notices such as the cache line included, stays under 150,000 characters, and trimmed JSON is still valid JSON. A JSON object keeps whole records of its largest list and gets a `truncated` field (`Showing 87 of 500 records …`); a top-level JSON array, alone or after a heading line such as `Query returned 500 rows:`, keeps its first items and is followed by a `[truncated: showing 120 of 500 items …]` line; when one record is still too big, long text values are cut to 2,000 characters. Other text is cut with a `[truncated: …]` note. Ask for a smaller page or narrower filters when you see one.
- **Call time.** A tool call still running after `MCP_TOOL_TIMEOUT_SECONDS` (default 200, at most 230) is stopped with "HaloPSA didn't answer within N s", before clients give up at about 240 seconds. Each HaloPSA request, attachment download included, has its own 60-second timeout with the same kind of message; `halopsa_query` gives up after 30 seconds.

## Configuration reference

Every setting is an environment variable (a `.env` file in the working directory or a parent is read too; copy `.env.example`). Settings marked *(secret)* also accept `<NAME>_FILE`, the path of a file holding the value, which is the safer choice in containers. Out-of-range or invalid values for the toolsets, write policy, cache, inbox, workflow, channel and tool timeout settings stop the server at startup with the reason.

| Variable | Default | Purpose |
|----------|---------|---------|
| **HaloPSA** | | |
| `HALOPSA_URL` | _(required)_ | HaloPSA tenant URL, e.g. `https://yourcompany.halopsa.com` |
| `HALOPSA_CLIENT_ID` | _(required)_ | Client ID of the HaloPSA API application |
| `HALOPSA_CLIENT_SECRET` | _(unset)_ | *(secret)* Only for the Client ID and Secret (Services) method |
| `HALOPSA_TIMEZONE` | _(unset, UTC)_ | IANA time zone of the organisation (e.g. `America/Los_Angeles`). Named in the session instructions so the model converts local times to UTC, and used for timesheet `utcoffset` when a call omits it |
| `HALOPSA_LOG_UPSTREAM_ERRORS` | `0` | `1` logs the first 500 characters of HaloPSA 4xx response bodies (Warning, line breaks stripped) to diagnose rejected requests. They can echo request data: turn it on briefly, then off. Never shown to MCP clients |
| `HALOPSA_SCHEMA_PATH` | `schema/catalog.json` beside the binary | Path to the reporting database schema catalog |
| **Server and URLs** | | |
| `HTTP_PORT` | `3000` | Listener port (HTTP mode) and sign-in page port (desktop stdio) |
| `AUTH_BASE_URL` | `http://localhost:3000` | Base URL MCP clients and browsers use for OAuth: the authorization server (issuer, `/authorize`, `/token`, `/register`), the `/.well-known/oauth-*` metadata, `WWW-Authenticate`, and the protected resource `${AUTH_BASE_URL}/mcp`. The HaloPSA redirect URI is always `${AUTH_BASE_URL}/callback` |
| `HALOPSA_PUBLIC_URL` | `${AUTH_BASE_URL}` | Base URL for user-facing links (`/login` sign-in links, the status page) and the webhook target `halopsa_setup_cache_webhook` registers (`${HALOPSA_PUBLIC_URL}/webhooks/halopsa`). When it differs from `AUTH_BASE_URL`, `${HALOPSA_PUBLIC_URL}/mcp` is also accepted as the OAuth resource; it never changes the HaloPSA redirect URI. `PUBLIC_BASE_URL` is accepted as an alias |
| `HTTP_BIND_ALL` | _(unset)_ | `1` binds the desktop stdio sign-in listener (and the channel's sign-in redirect) to every interface instead of localhost |
| `HALOPSA_AUTO_OPEN_LOGIN` | `1` | Desktop stdio and channel: open the sign-in page in a browser when not signed in. `0` disables |
| `TRUSTED_PROXY_CIDRS` | RFC 1918 private ranges | Comma-separated CIDRs trusted for `X-Forwarded-*`; `none` disables |
| `LOG_FORMAT` | `text` (`json` in the Docker image) | `json` for structured logs, `text` for human-readable console output |
| **Sessions and token storage** | | |
| `HALOPSA_TOKEN_STORE_BACKEND` | `file` | `file`, or `redis` for multi-replica HTTP |
| `HALOPSA_TOKEN_STORE` | `./data/tokens.json` | Encrypted token store path (file backend). The built API catalog is cached in an `api-catalog` folder beside it when there's no Redis |
| `HALOPSA_REDIS_CONNECTION` | _(unset)_ | *(secret)* StackExchange.Redis connection string, used when the token store backend or `HALOPSA_CACHE` is `redis`; with it, the event inbox, workflow proposals, confirmation tokens and API catalog are shared through Redis too |
| `HALOPSA_DPKEY_DIR` | `./data/dp-keys` | DataProtection key ring. Replicas must share it |
| `HALOPSA_DPKEY_CERT_FILE` | _(unset)_ | PFX certificate that encrypts the key ring at rest. Without it, anyone who can read `HALOPSA_DPKEY_DIR` can decrypt stored tokens |
| `HALOPSA_DPKEY_CERT_PASSWORD` | _(unset)_ | *(secret)* Password of that certificate |
| `MCP_ACCESS_TOKEN_TTL_SECONDS` | `3600` | Lifetime of an MCP bearer token (300-86400). Clients renew it with their refresh token |
| `MCP_SESSION_MAX_AGE_DAYS` | `30` | Absolute session lifetime from sign-in (1-365); after it, refresh fails and the user signs in again (desktop stdio included) |
| **MCP transport** | | |
| `MCP_HTTP_STATELESS` | `auto` | `1`, `0` or `auto`. Stateless serves every `POST /mcp` independently, with no `Mcp-Session-Id` affinity. `auto` turns it on when `HALOPSA_TOKEN_STORE_BACKEND=redis`. Needed for several replicas and for callers that don't stick to one pod (Claude.ai org connectors). 2026-07-28 clients are always served statelessly. See [MCP protocol and limits](#mcp-protocol-and-limits) |
| `MCP_HTTP_IDLE_TIMEOUT_MINUTES` | SDK default | When not stateless: idle lifetime of an initialize-handshake session before it answers 404 |
| `MCP_TOOL_TIMEOUT_SECONDS` | `200` | Longest a tool call may run (1-230) before it's stopped with "HaloPSA didn't answer within N s" |
| `MCP_CORS_ALLOWED_ORIGINS` | `https://claude.ai` | Comma-separated browser origins allowed for MCP and OAuth CORS (needed for Claude.ai connectors) |
| **Client registration (DCR)** | | |
| `MCP_DCR_INITIAL_ACCESS_TOKEN` | _(unset)_ | *(secret)* When set, `/register` needs it as a bearer, unless `MCP_ALLOW_OPEN_DCR=1`. Advertised in the authorization server metadata |
| `MCP_ALLOW_OPEN_DCR` | _(unset)_ | `1` allows unauthenticated DCR (needed for Claude.ai org connectors). Rate-limited |
| `MCP_DCR_ALLOWED_REDIRECT_URIS` | _(unset)_ | Comma-separated redirect URI allowlist, enforced at `/register` and `/authorize` after normalization. `--http` refuses to start with open DCR unless this is set |
| `MCP_DCR_ALLOW_ANY_REDIRECT` | _(unset)_ | `1` allows open DCR with no allowlist. Local testing only |
| **Tools** | | |
| `MCP_TOOLSETS` | `core,api,tickets,crm,assets,time,kb,reporting` | Toolsets to offer; `events` and `workflow` join the defaults when their features run, `sales` and `billing` are opt-in; `default` adds the defaults and `all` every one (e.g. `default,billing`). See [Tools and toolsets](#tools-and-toolsets) |
| `MCP_ENABLED_TOOLS` | _(every tool in the enabled toolsets)_ | Comma-separated allowlist within the enabled toolsets, e.g. `halopsa_query,halopsa_list_tickets,halopsa_list_agents`. A name that isn't a tool (including a removed one), or whose toolset isn't enabled, stops the server at startup |
| `HALOPSA_ATTACHMENT_HOSTS` | `*.haloservicedesk.com` | Hosts `halopsa_download_attachment` may fetch HaloPSA's download links from, besides the HaloPSA host: host names or `*.domain` patterns, HTTPS on the default port only. Set it when your instance stores files elsewhere |
| `HALOPSA_ATTACHMENT_MAX_BYTES` | `10485760` | Largest attachment `halopsa_download_attachment` fetches or `halopsa_upload_attachment` (and attachments on tickets and actions) sends |
| `HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES` | `1048576` | Largest image `halopsa_download_attachment` returns as an image; larger ones return name, type and size only. At most `HALOPSA_ATTACHMENT_MAX_BYTES` |
| `HALOPSA_ATTACHMENT_INLINE_BYTES` | `102400` | Largest non-text, non-image file it returns as an embedded resource; larger ones return name, type and size only. At most `HALOPSA_ATTACHMENT_MAX_BYTES` |
| **Raw API catalog and write policy** | | |
| `HALOPSA_API_CATALOG` | `on` | `off` stops the server fetching the OpenAPI spec and building the [API operation catalog](#raw-api-catalog-and-the-write-policy); the raw API tools then refuse every call |
| `HALOPSA_SPEC_FILE` | _(unset)_ | Local copy of the HaloPSA OpenAPI spec, used instead of fetching it from the instance |
| `HALOPSA_READ_ONLY` | `false` | `true` refuses every write: the typed write tools, POST and DELETE through `halopsa_api_invoke`, and applying `halopsa_setup_cache_webhook` |
| `HALOPSA_API_MAX_TIER` | `write` | Highest risk tier the raw API tools run without confirmation: `read`, `read-sensitive`, `write`, `side-effect`, `admin` or `destructive` |
| `HALOPSA_API_ALLOW_ADMIN` | `false` | `true` lets `halopsa_api_invoke` run `admin` operations (with confirmation unless `HALOPSA_API_MAX_TIER` is `admin` or higher) |
| `HALOPSA_API_ALLOW_DELETE` | `false` | `true` lets `halopsa_api_invoke` run DELETEs (with confirmation unless `HALOPSA_API_MAX_TIER` is `destructive`) |
| `HALOPSA_API_ALLOW` | _(unset)_ | Comma-separated path globs (`/Tickets*`, `POST /Actions`); when set, only matching operations are reachable. A pattern whose first segment has no `*` also unblocks `blocked` operations it matches |
| `HALOPSA_API_DENY` | _(unset)_ | Comma-separated path globs refused outright; deny wins over allow |
| **Read cache** | | |
| `HALOPSA_CACHE` | `memory` | `off` (every read goes to HaloPSA), `memory` (in process) or `redis` (in process plus Redis, shared by replicas). See [Caching](#caching) |
| `HALOPSA_CACHE_TIERS` | `reference` | Cached tiers, comma-separated: `reference`, `entity`, `list`, `sql` (or `none`) |
| `HALOPSA_CACHE_REFERENCE_TTL_SECONDS` | `900` | TTL for reference data. Likewise `HALOPSA_CACHE_ENTITY_TTL_SECONDS` (`60`), `HALOPSA_CACHE_LIST_TTL_SECONDS` (`30`) and `HALOPSA_CACHE_SQL_TTL_SECONDS` (`60`). `0` turns the tier off |
| `HALOPSA_CACHE_MAX_ENTRY_BYTES` | `1048576` | Responses larger than this aren't cached |
| `HALOPSA_CACHE_MEMORY_LIMIT_MB` | `64` | Size limit of the in-process cache |
| `HALOPSA_CACHE_WEBHOOK_TTL_SECONDS` | `900` | TTL for webhook-covered reads in `redis` mode when `HALOPSA_WEBHOOK_SECRET` is set (memory mode keeps tier TTLs). `0` stops caching covered reads beyond `HALOPSA_CACHE_TIERS` |
| **Webhook receiver and event inbox** | | |
| `HALOPSA_WEBHOOK_SECRET` | _(unset)_ | *(secret)* Turns on `POST /webhooks/halopsa` (HTTP mode) and is its Basic-auth password. See [Webhook receiver](#webhook-receiver) |
| `HALOPSA_WEBHOOK_USERNAME` | `halopsa-mcp` | Basic-auth username for the webhook |
| `HALOPSA_EVENTS_RETENTION_HOURS` | `168` | How long the [event inbox](#event-inbox) keeps events (1-8784) |
| `HALOPSA_EVENTS_MAX` | `10000` | Most events the inbox keeps per tenant (1-1000000); the oldest are trimmed first |
| `HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES` | `30` | How long a claim on an event lasts before the event is new again (1-10080) |
| **Workflow worker** | | |
| `HALOPSA_WORKFLOW_ENABLED` | `false` | `true` turns the [workflow worker](#workflow-worker) on (HTTP mode only); its other settings are then required |
| `HALOPSA_WORKFLOW_PROVIDER` | `anthropic` | Model provider: `anthropic`, `openai`, `azure-openai`, `github-models`, `gemini` or `openai-compatible` |
| `HALOPSA_WORKFLOW_API_KEY` | _(required with the worker)_ | *(secret)* Model API key for the configured provider. Falls back to `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, `GITHUB_TOKEN` or `GEMINI_API_KEY` for matching providers. On its own it doesn't turn the worker on |
| `HALOPSA_WORKFLOW_BASE_URL` | _(per provider)_ | Override base URL (required for `azure-openai` and `openai-compatible`; HTTPS or localhost HTTP) |
| `HALOPSA_WORKFLOW_API_VERSION` | _(unset)_ | Optional Azure OpenAI `api-version` query parameter (when set, uses `/openai/deployments/{model}/chat/completions`; otherwise `/openai/v1/chat/completions`) |
| `ANTHROPIC_API_KEY` | _(fallback for `anthropic`)_ | *(secret)* Legacy/standard Anthropic key fallback when `HALOPSA_WORKFLOW_API_KEY` isn't set. On its own it doesn't turn the worker on |
| `HALOPSA_WORKFLOW_CLIENT_ID` | _(required with the worker)_ | Client ID of the worker's HaloPSA API application |
| `HALOPSA_WORKFLOW_CLIENT_SECRET` | _(required with the worker)_ | *(secret)* Its client secret |
| `HALOPSA_WORKFLOW_RULES_FILE` | _(required with the worker)_ | Path to the JSON rules file |
| `HALOPSA_WORKFLOW_NOTE_OUTCOME_ID` | _(required with the worker)_ | Outcome used for the proposal note, and for applying a proposal that names no outcome |
| `HALOPSA_WORKFLOW_MODEL` | _(per provider)_ | Default model (`claude-opus-5-5` for `anthropic`, `gpt-5` for `openai`, `openai/gpt-5` for `github-models`, `gemini-2.5-pro` for `gemini`; required for `azure-openai` and `openai-compatible`); rules can override it |
| `HALOPSA_WORKFLOW_EFFORT` | `medium` (`anthropic`), `none` (others) | Default effort: `none`, `low`, `medium`, `high`, `xhigh` or `max`; rules can override it |
| `HALOPSA_WORKFLOW_APPROVERS` | _(any agent)_ | Comma-separated agent ids whose approval notes count |
| `HALOPSA_WORKFLOW_AGENT_ID` | _(from `/Agent/me`)_ | The service agent's id, if `/Agent/me` doesn't return it. Without either, note approvals are refused |
| `HALOPSA_WORKFLOW_PROPOSAL_TTL_HOURS` | `72` | How long a proposal can be approved (1-720) |
| `HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY` | `100` | Model runs per UTC day, per tenant, across replicas (1-100000) |
| `HALOPSA_WORKFLOW_CONCURRENCY` | `2` | Events processed at once per replica (1-16) |
| `HALOPSA_WORKFLOW_RUN_TOKEN_BUDGET` | `150000` | Input plus output tokens one run may use across its model calls (10000-2000000); rules can override it |
| `HALOPSA_WORKFLOW_RUN_TIMEOUT_SECONDS` | `120` | Wall-clock limit for one run (10-900); rules can override it |
| `HALOPSA_WORKFLOW_POLL_SECONDS` | `10` | How often the inbox is polled (1-300) |
| **Open Backbone (standalone proposals, triggers & headless auth)** | | See [docs/INTEROP-SPEC.md](docs/INTEROP-SPEC.md) |
| `HALOPSA_PROPOSALS_ENABLED` | `false` | `true` enables the standalone proposal engine and `halopsa_workflow_proposal_create` without an LLM API key or rules file |
| `HALOPSA_TRIGGERS_FILE` | _(unset)_ | Path to the JSON trigger config (`{"triggers": [...]}`; see [docs/triggers.example.json](docs/triggers.example.json)) for signed CloudEvents 1.0 event and 5-field cron webhooks |
| `HALOPSA_TRIGGERS_TIMEOUT_SECONDS` | `15` | Per-attempt timeout for outbound trigger webhooks (1-120) |
| `HALOPSA_TRIGGERS_MAX_RETRIES` | `3` | Retry count on 408/429/5xx/network trigger delivery errors (0-5) |
| `MCP_CLIENT_CREDENTIALS_ENABLED` | `false` | `true` enables OAuth 2.1 `grant_type=client_credentials` on `/token` (`client_secret_basic` and `client_secret_post`) |
| `MCP_SERVICE_CLIENT_ID` | _(required with client_credentials)_ | Client ID presented by headless external runners at `/token` |
| `MCP_SERVICE_CLIENT_SECRET` | _(required with client_credentials)_ | *(secret)* Client secret presented by headless external runners at `/token` |
| `HALOPSA_SERVICE_CLIENT_ID` | _(falls back to `HALOPSA_WORKFLOW_CLIENT_ID`)_ | HaloPSA API-only app client ID used server-side for `client_credentials` and trigger ticket conditions |
| `HALOPSA_SERVICE_CLIENT_SECRET` | _(falls back to `HALOPSA_WORKFLOW_CLIENT_SECRET`)_ | *(secret)* HaloPSA API-only app client secret |
| `HALOPSA_SERVICE_SCOPES` | `read:tickets edit:tickets read:customers read:assets read:knowledge` | Space-separated HaloPSA scopes requested for `client_credentials` sessions |
| **Ticket Playbooks (PostgreSQL + AI)** | | See [docs/playbooks.example.json](docs/playbooks.example.json) |
| `HALOPSA_PLAYBOOKS_ENABLED` | `false` | `true` enables PostgreSQL-backed Ticket Playbooks categorization, match counting, proactive ticket hints, and automatic likely-solution / custom-kind actions (HTTP mode) |
| `HALOPSA_POSTGRES_CONNECTION` | _(required with playbooks)_ | *(secret)* PostgreSQL connection string (`Npgsql` format; supports `_FILE`) |
| `HALOPSA_PLAYBOOKS_CONFIG_FILE` | _(built-in `solution` kind)_ | Optional JSON file defining custom playbook `kinds` (`solution`, `procedure`, `investigation`, `dispatch`, `scheduling`, or any custom MSP kind), thresholds, actions, and prompts |
| `HALOPSA_PLAYBOOKS_MIN_COUNT` | `3` | Default number of matching observations before a playbook auto-applies (1-1000) |
| `HALOPSA_PLAYBOOKS_NOTE_OUTCOME_ID` | _(falls back to `HALOPSA_WORKFLOW_NOTE_OUTCOME_ID`)_ | HaloPSA outcome ID for private non-emailing playbook notes |
| `HALOPSA_PLAYBOOKS_MODEL` | _(falls back to `HALOPSA_WORKFLOW_MODEL`)_ | Optional model override for playbook extraction and matching |
| `HALOPSA_PLAYBOOKS_MAX_RUNS_PER_DAY` | `200` | Daily AI playbook calls per tenant (1-100000) |
| `HALOPSA_PLAYBOOKS_CONCURRENCY` | `2` | Concurrent ticket playbook workers per replica (1-16) |
| **Claude Code channel** (environment of the local `--channel` process) | | |
| `HALOPSA_CHANNEL_SERVER_URL` | _(required)_ | MCP endpoint of the HTTP deployment, e.g. `https://mcp.example.com/mcp`. HTTPS, or HTTP to localhost |
| `HALOPSA_CHANNEL_POLL_SECONDS` | `15` | Poll interval (5-3600). Failures back off, doubling up to 5 minutes |
| `HALOPSA_CHANNEL_MAX_PER_POLL` | `10` | Notifications per poll (1-50) |
| `HALOPSA_CHANNEL_RECORD_TYPES` | all | Comma-separated record types: `ticket`, `client`, `site`, `user`, `asset`, `ticket_type`, `unknown` |
| `HALOPSA_CHANNEL_EVENTS` | all | Comma-separated event names, case-insensitive, such as `Ticket Updated by User,New Ticket Logged` |
| `HALOPSA_CHANNEL_AGENT_IDS` | all | Only events whose `agent_id` is listed |
| `HALOPSA_CHANNEL_RECORD_IDS` | all | Only events for these record ids, or client events whose `related_ticket_ids` include one |
| `HALOPSA_CHANNEL_DATA_DIR` | `<local app data>/halopsa-mcp/channel` | Sign-in, its DataProtection keys and the poll cursor |
| `HALOPSA_CHANNEL_CALLBACK_PORT` | `3335` | Loopback port of the sign-in redirect |
| **Health and metrics** | | |
| `MCP_METRICS_ENABLED` | `0` | `1` serves `/metrics` (Prometheus text format), gated by `MCP_METRICS_TOKEN`. See [Metrics](#metrics) |
| `MCP_METRICS_TOKEN` | _(unset)_ | Bearer token required for `/metrics`; without it `/metrics` isn't served |
| `MCP_READY_VERBOSE` | `0` | `1` adds detailed checks to `/ready`, for trusted scrapers |

## Helm

The Helm chart at `helm/halopsa-mcp/` ships with hardened defaults: read-only root filesystem, `seccompProfile: RuntimeDefault`, no auto-mounted SA token, **NetworkPolicy enabled by default**, PodDisruptionBudget, and a generated Secret for `dcrInitialAccessToken` / client secret / Redis connection.

The chart isn't published to a chart repository; install it from a checkout of the [release](https://github.com/redanthrax/halopsa-mcp/releases) tag you deploy. The chart's `appVersion` matches that release, so the default image tag is the same version:

```bash
git clone --depth 1 --branch vX.Y.Z https://github.com/redanthrax/halopsa-mcp.git
cd halopsa-mcp
```

```bash
helm upgrade --install halopsa-mcp helm/halopsa-mcp/ \
  --namespace halopsa-mcp --create-namespace \
  --set halopsa.url=https://yourcompany.halopsa.com \
  --set halopsa.clientId=your-client-id \
  --set halopsa.authBaseUrl=https://mcp.example.com \
  --set halopsa.publicBaseUrl=https://mcp.example.com \
  --set ingress.enabled=true \
  --set ingress.hosts[0].host=mcp.example.com \
  --set networkPolicy.enabled=true \
  --set dcrInitialAccessToken=$(openssl rand -hex 32)
```

For a confidential client (Client ID + Secret method) provide the secret without committing it:
```bash
--set-file halopsa.clientSecret=./halopsa-client-secret.txt
```

For multiple replicas (HA), use a shared Redis session store:
```bash
--set replicaCount=3 \
--set halopsa.tokenStore.backend=redis \
--set halopsa.redisConnection='redis-master:6379,password=...,ssl=true'
```

Production checklist:
- [ ] TLS terminated by ingress (for example with cert-manager)
- [ ] `networkPolicy.enabled=true` (adjust ingress namespace if not using ingress-nginx)
- [ ] `AUTH_BASE_URL` / `halopsa.authBaseUrl` matches public connector URL
- [ ] HaloPSA Login Redirect URL includes `https://<host>/callback`
- [ ] Public discovery endpoints return `200`: `/.well-known/oauth-*` and `/.well-known/mcp/schema`
- [ ] Claude connector: open DCR + CORS + redirect allowlist (`values-claude-connector.example.yaml`)
- [ ] `image.digest` set to `sha256:...` (preferred) or `image.tag` pinned to a SemVer — not `latest`
- [ ] Image pulled from your own registry (mirrored from Docker Hub)
- [ ] DataProtection key ring protected at rest (`HALOPSA_DPKEY_CERT_FILE`) and backed up (see [Limitations](#limitations))
- [ ] `halopsa.publicBaseUrl` set to the externally reachable URL (e.g. `https://mcp.example.com`)

### Helm values

| Key | Default | Purpose |
|-----|---------|---------|
| `replicaCount` | `1` | Increase when `halopsa.tokenStore.backend=redis`. |
| `halopsa.tokenStore.backend` | `file` | `file` for single replica; `redis` for HA. |
| `halopsa.redis.connection` (or `halopsa.redisConnection`) | `""` | StackExchange.Redis connection string, passed when the token store or the cache uses Redis. Or name a Secret in `halopsa.redis.existingSecret` (key `halopsa.redis.existingSecretKey`). |
| `image.digest` | `""` | **Production:** `sha256:...` from release attestation or `docker buildx imagetools inspect`. |
| `image.tag` | `""` (Chart.appVersion) | Used when `image.digest` is empty. |
| `serviceAccount.create` | `true` | |
| `serviceAccount.automountServiceAccountToken` | `false` | App does not call the K8s API. |
| `securityContext.readOnlyRootFilesystem` | `true` | Writable paths are PVC + tmpfs `/tmp`. |
| `podSecurityContext.seccompProfile.type` | `RuntimeDefault` | |
| `networkPolicy.enabled` | `true` | Restricts ingress to the release namespace and egress to DNS / `:443` / IMDS. Set `false` only for constrained clusters. |
| `podDisruptionBudget.enabled` | `false` | Only useful with replicaCount > 1. |
| `dcrInitialAccessToken` | `""` | When set, gates `/register`. Stored in the chart's Secret. |
| `dcrAllowedRedirectUris` | the two Claude.ai callbacks | DCR redirect URI allowlist (comma-separated absolute URIs). |
| `dcrAllowOpen` | `false` | `MCP_ALLOW_OPEN_DCR=1`: unauthenticated DCR even with `dcrInitialAccessToken` set. |
| `dcrAllowAnyRedirect` | `false` | `MCP_DCR_ALLOW_ANY_REDIRECT=1`. Local testing only. |
| `cors.allowedOrigins` | `https://claude.ai` | `MCP_CORS_ALLOWED_ORIGINS`. |
| `mcp.httpStateless` | `""` (auto) | `MCP_HTTP_STATELESS`: `"1"` stateless, `"0"` sessions (needs affinity). |
| `halopsa.url`, `clientId`, `authBaseUrl`, `publicBaseUrl`, `timezone` | | `HALOPSA_URL`, `HALOPSA_CLIENT_ID`, `AUTH_BASE_URL`, `HALOPSA_PUBLIC_URL`, `HALOPSA_TIMEZONE`. |
| `halopsa.clientSecret` | `""` | Stored in the chart's Secret. |
| `halopsa.cache.mode` | `memory` | HaloPSA read cache: `off`, `memory` (per pod) or `redis` (shared; needs the Redis connection). See [Caching](#caching). |
| `halopsa.cache.tiers` | `reference` | Cached tiers, comma-separated: `reference`, `entity`, `list`, `sql`. |
| `halopsa.cache.ttlSeconds.*` | `900` / `60` / `30` / `60` | TTL per tier (`reference`, `entity`, `list`, `sql`). `0` turns a tier off. |
| `halopsa.cache.maxEntryBytes` | `1048576` | Responses larger than this aren't cached. |
| `halopsa.cache.memoryLimitMb` | `64` | Size limit of the in-process cache per pod. |
| `halopsa.cache.webhookTtlSeconds` | `900` | TTL for webhook-covered reads in `redis` mode when the webhook is enabled. `0` stops caching them beyond `tiers`. |
| `halopsa.webhook.secret`, `halopsa.webhook.username` | `""` | The [webhook receiver](#webhook-receiver)'s Basic-auth secret (stored in the chart's Secret) and username. |
| `halopsa.events.retentionHours` | `168` | How long the [event inbox](#event-inbox) keeps events. |
| `halopsa.events.max` | `10000` | Most events the inbox keeps; the oldest are trimmed first. |
| `halopsa.events.claimTimeoutMinutes` | `30` | How long a claim on an event lasts before it's new again. |
| `halopsa.workflow.enabled` | `false` | Runs the [workflow worker](#workflow-worker) (sets `HALOPSA_WORKFLOW_ENABLED=true`). Needs the webhook secret, a model API key, the worker's client credentials, `noteOutcomeId` and rules. |
| `halopsa.workflow.provider`, `baseUrl`, `apiVersion` | `""` | Provider (`anthropic`, `openai`, `azure-openai`, `github-models`, `gemini`, `openai-compatible`) and optional endpoint overrides. |
| `halopsa.workflow.apiKey` / `anthropicApiKey` / `clientSecret` | `""` | Stored in the chart's Secret. Or set `halopsa.workflow.existingSecret` with keys `workflow_api_key` (or `anthropic_api_key` for Anthropic, overridable via `apiKeySecretKey`) and `halopsa_workflow_client_secret`. |
| `halopsa.workflow.clientId`, `noteOutcomeId` | `""` | The worker's HaloPSA API application and private-note outcome. |
| `halopsa.workflow.rules` | `""` | Rules file JSON, rendered to a ConfigMap and mounted at `/app/workflow/rules.json`. Or name your own ConfigMap (key `rules.json`) in `halopsa.workflow.existingRulesConfigMap`. |
| `halopsa.workflow.model`, `effort`, `approvers`, `agentId`, `proposalTtlHours`, `maxRunsPerDay`, `concurrency`, `runTokenBudget`, `runTimeoutSeconds` | see values | Map to the `HALOPSA_WORKFLOW_*` settings. |
| `halopsa.dpKeyDir` | `/app/data/dp-keys` | DataProtection keys directory. |
| `logFormat` | `json` | Use `text` only for debugging. |
| `readyVerbose` | `false` | Set true for trusted in-cluster scrapers only. |
| `halopsa.toolsets`, `halopsa.enabledTools` | `""` | `MCP_TOOLSETS` and `MCP_ENABLED_TOOLS`. Empty keeps the server's defaults. |
| `halopsa.readOnly` | `""` | `HALOPSA_READ_ONLY`. |
| `halopsa.api.maxTier`, `allowAdmin`, `allowDelete`, `allow`, `deny` | `""` | `HALOPSA_API_MAX_TIER`, `HALOPSA_API_ALLOW_ADMIN`, `HALOPSA_API_ALLOW_DELETE`, `HALOPSA_API_ALLOW`, `HALOPSA_API_DENY`. |
| `mcp.toolTimeoutSeconds` | `""` | `MCP_TOOL_TIMEOUT_SECONDS`. |
| `extraEnv` | `[]` | More container environment, rendered verbatim (`name` with `value` or `valueFrom`). |
| `extraEnvFrom` | `[]` | `envFrom` sources, rendered verbatim (`configMapRef` or `secretRef`). |
| `persistence.enabled` | `true` | RWO PVC for tokens, DataProtection keys and the cached API catalog. |

Each of these values is only rendered when set, so an empty value keeps the server's default. Any other setting in the [configuration reference](#configuration-reference) goes in `extraEnv` or `extraEnvFrom`, for example:

```yaml
extraEnv:
  - name: HALOPSA_ATTACHMENT_HOSTS
    value: files.example.com
  - name: MCP_METRICS_ENABLED
    value: "1"
  - name: MCP_METRICS_TOKEN
    valueFrom:
      secretKeyRef: { name: halopsa-mcp-metrics, key: token }
```

## Security

### Security posture

- OAuth 2.1 Authorization Code + PKCE
- Short-lived bearer tokens (`mcp_*`, 1 hour by default) and one-time rotating refresh tokens (`mcr_*`); replaying a rotated refresh token revokes the session, and sessions end after 30 days
- Dynamic Client Registration optionally gated by Initial Access Token
- SQL allowlist (`SqlGuard`) on `halopsa_query`: only `SELECT`/`WITH … SELECT`, no comments/`;`/DDL/DML/EXEC, 8000-char cap
- HSTS + ForwardedHeaders enabled in HTTP mode
- Tokens + DCR registrations encrypted at rest via ASP.NET DataProtection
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
- **SqlGuard enforces read-only SQL by design.** `halopsa_query` accepts only `SELECT` / `WITH … SELECT` against the reporting database — no DDL, DML, comments, or multi-statement batches. Other tools use typed REST endpoints, or the API catalog under the [write policy](#raw-api-catalog-and-the-write-policy); restrict surface area with `MCP_TOOLSETS`, `MCP_ENABLED_TOOLS`, `HALOPSA_READ_ONLY` and `HALOPSA_API_ALLOW`/`HALOPSA_API_DENY`.
- **Secrets should use `*_FILE` mounts in production.** Prefer `HALOPSA_REDIS_CONNECTION_FILE` and `MCP_DCR_INITIAL_ACCESS_TOKEN_FILE` over plain env vars so values never appear in `/proc/<pid>/environ` or `kubectl describe`.
- **Redirect URIs are normalized at registration** (lowercase host, default port stripped, trailing slash removed) so `/cb` and `/cb/` match consistently. Optionally enforce a strict callback allowlist with `MCP_DCR_ALLOWED_REDIRECT_URIS`.

**Out of scope / residual risk**

- A malicious but authenticated user can invoke every enabled tool with their own HaloPSA rights (by design).
- File-backend multi-replica sync is eventually consistent; use Redis for strict HA.
- Container images are signed with cosign (keyless, Sigstore) and include SPDX SBOMs in the OCI manifest; CycloneDX SBOMs are attached to GitHub release builds for admission-policy verification (Ratify/Kyverno).

### Limitations

- **File backend is best-effort multi-replica.** Default `HALOPSA_TOKEN_STORE_BACKEND=file` uses a local encrypted JSON file + RWO PVC with FileSystemWatcher reload. OAuth flow state and DCR registrations follow the same pattern. For `replicaCount > 1`, set `halopsa.tokenStore.backend=redis` and provide `HALOPSA_REDIS_CONNECTION` (or `HALOPSA_REDIS_CONNECTION_FILE`) so sessions, OAuth state, and DCR are atomically shared.
- **MCP sessions for initialize-handshake clients are process-local in the SDK** unless you enable stateless mode. Clients on the 2026-07-28 protocol revision or later are always served statelessly. With `replicaCount > 1`, set `MCP_HTTP_STATELESS=1` (auto when `backend=redis`) so each `POST /mcp` is handled independently — this matches how Claude.ai's connector backend calls tools without cookie affinity. Otherwise, route by `Mcp-Session-Id` (nginx `upstream-hash-by: $http_mcp_session_id`) or scale to one replica.
- **DataProtection keys on the volume.** Surviving a cluster rebuild requires backing up the key ring; protect it at rest with `HALOPSA_DPKEY_CERT_FILE`.
- **Single HaloPSA tenant per deployment.**

### Supply chain

Release tags (`v*`) trigger `.github/workflows/docker-build.yml`, which:

1. Builds multi-arch images (`linux/amd64`, `linux/arm64`)
2. Attaches an SPDX SBOM to the OCI manifest (`sbom: true`)
3. Signs with cosign keyless (GitHub OIDC → Sigstore)
4. Publishes a CycloneDX SBOM artifact for offline verification

Verify at deploy time:

```bash
cosign verify redanthrax/halopsa-mcp:<version> --certificate-identity-regexp='.*' --certificate-oidc-issuer-regexp='.*'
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

`/health` (liveness) and `/ready` (readiness) are always served without auth. `/ready` returns only `{status}` unless `MCP_READY_VERBOSE=1`, which adds the token store, schema and [API catalog](#raw-api-catalog-and-the-write-policy) checks; set it only for trusted scrapers.

Every tool call also logs one `tool_audit` line (`user`, `tool`, `args_hash`, `traceId`, `status`: `ok`, `error`, `rejected`, `timeout` or `exception`).

## Troubleshooting

**"NOT AUTHENTICATED"**
1. Desktop stdio: call `halopsa_setup` or open `http://localhost:3000/` and use the login URL in your browser. If port 3000 is in use, the log names the fallback port and its login URL.
2. After signing in, retry in your MCP client; no restart is needed.
3. Remote HTTP clients: reconnect the integration or start a new session. Sessions end after `MCP_SESSION_MAX_AGE_DAYS`.

**The server stops at startup**
The log names the setting. Common causes after an upgrade: `MCP_ENABLED_TOOLS` names a removed tool or one whose toolset isn't in `MCP_TOOLSETS`; `HALOPSA_WORKFLOW_ENABLED=true` without the API key or the other workflow settings; an out-of-range number; or HTTP mode with open client registration and no `MCP_DCR_ALLOWED_REDIRECT_URIS`. See the [migration guide](docs/MIGRATION-2.0.md).

**"Tool '…' is not enabled on this deployment"**
The tool's toolset isn't enabled or `MCP_ENABLED_TOOLS` leaves it out. See [Tools and toolsets](#tools-and-toolsets).

**"HaloPSA didn't answer within N s"**
HaloPSA was too slow for one request (60 s) or the whole call (`MCP_TOOL_TIMEOUT_SECONDS`). Ask for a smaller page, a narrower filter or a smaller `TOP N`.

**A result says `truncated`**
It would have been over 150,000 characters. Ask for fewer rows or fields; lists keep their first records, and the JSON before the note is complete and valid.

**A status change reports `status.applied=false`**
HaloPSA's ticket workflow didn't allow that status from the current step. Use the outcome the workflow expects for that change; see [Write semantics](#write-semantics).

**SQL errors**
`halopsa_query` returns HaloPSA's reason for rejected SQL, with a column suggestion when a name is wrong. Column names are database names (call `halopsa_get_schema` or `halopsa_db_catalog`), `ORDER BY` needs `TOP N`, and datetimes are UTC. For satisfaction surveys use the `feedback` table.

**The raw API tools refuse every call**
The operation catalog isn't loaded. With `MCP_READY_VERBOSE=1`, `/ready` shows `checks.api_catalog` and why; `HALOPSA_SPEC_FILE` can supply the spec when the instance's can't be fetched.

**A cached result is stale**
Call `halopsa_clear_cache`, or set up the [webhook receiver](#webhook-receiver) so HaloPSA changes evict the cache.

**Timesheet record not found**
1. Look up the timesheet ID with `halopsa_query`: `SELECT TSid, TSunum, TSdate FROM timesheet WHERE TSunum = <agent_id> AND TSdate >= '2026-03-04T00:00:00Z'`
2. If no record exists for the date, call `halopsa_create_timesheet` before updating it.

## Requirements

- A HaloPSA instance with an API application (see [Quick start](#1-create-a-halopsa-api-application))
- The .NET 11 SDK to build from source, or Docker

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md). Security issues: [SECURITY.md](SECURITY.md).

## License

MIT — see [LICENSE](LICENSE).
