# Hero Capabilities Usage Guide

A practical, day-to-day playbook for MSP technicians, service desk leads, and platform engineers using **HaloPSA MCP Server** with **Claude**, **ChatGPT**, **GitHub Copilot**, **Microsoft 365 Copilot**, **Gemini**, or external automation runners.

- Need installation & deployment steps? See **[Setup & Deployment Guide](SETUP.md)** (Local, Docker, Kubernetes).
- Need the complete tool, prompt, resource, and write-policy catalog? See **[Complete MCP Surface](MCP-SURFACE.md)**.
- Need the wire-level CloudEvents / HMAC / `client_credentials` specification? See **[Open Interop Spec](INTEROP-SPEC.md)**.

## Contents

- [1. Ticket Playbooks — Turn Repetitive Work Into Automatic Guidance](#1-ticket-playbooks--turn-repetitive-work-into-automatic-guidance)
  - [Scenario A: Auto-learn recurring fixes from closed tickets](#scenario-a-auto-learn-recurring-fixes-from-closed-tickets)
  - [Scenario B: Capture a repeatable SOP mid-ticket (Shared Mailbox Access)](#scenario-b-capture-a-repeatable-sop-mid-ticket-shared-mailbox-access)
  - [Scenario C: Trigger an external skill runner for pre-action investigations (Email Quarantine Release)](#scenario-c-trigger-an-external-skill-runner-for-pre-action-investigations-email-quarantine-release)
  - [Scenario D: Custom Dispatch & Scheduling playbooks](#scenario-d-custom-dispatch--scheduling-playbooks)
  - [Managing & tuning playbooks over time](#managing--tuning-playbooks-over-time)
- [2. Open Automation Backbone — Connect HaloPSA to Any Skill Runner or Scheduler](#2-open-automation-backbone--connect-halopsa-to-any-skill-runner-or-scheduler)
  - [Trigger types: Event, Cron, and On-Demand](#trigger-types-event-cron-and-on-demand)
  - [Testing a trigger safely before going live](#testing-a-trigger-safely-before-going-live)
  - [Headless runner authentication & safe write-back](#headless-runner-authentication--safe-write-back)
- [3. Multi-Provider AI Workflow Worker & Human-in-the-Loop Proposals](#3-multi-provider-ai-workflow-worker--human-in-the-loop-proposals)
  - [Authoring rules and choosing a model provider](#authoring-rules-and-choosing-a-model-provider)
  - [Reviewing and approving `WF-XXXXXX` proposals](#reviewing-and-approving-wf-xxxxxx-proposals)
- [4. Daily Tech Workflows on the Complete MCP Surface](#4-daily-tech-workflows-on-the-complete-mcp-surface)
  - [Using the 9 built-in MCP prompts](#using-the-9-built-in-mcp-prompts)
  - [Safe ticket mutations (no accidental emails or broken statuses)](#safe-ticket-mutations-no-accidental-emails-or-broken-statuses)
  - [Reporting SQL without guessing table names](#reporting-sql-without-guessing-table-names)
  - [Reaching any HaloPSA REST endpoint via the Raw API catalog](#reaching-any-halopsa-rest-endpoint-via-the-raw-api-catalog)

---

## 1. Ticket Playbooks — Turn Repetitive Work Into Automatic Guidance

**Ticket Playbooks** turns recurring troubleshooting fixes, service-desk procedures, pre-action investigations, dispatch rules, and scheduling checklists into persistent PostgreSQL playbooks (`pb_<16 hex>`).

**Prerequisites:** HTTP mode with `HALOPSA_PLAYBOOKS_ENABLED=true`, PostgreSQL (`HALOPSA_POSTGRES_CONNECTION`), an AI provider key (`HALOPSA_WORKFLOW_PROVIDER` + `HALOPSA_WORKFLOW_API_KEY` or provider env var), HaloPSA webhooks configured (`HALOPSA_WEBHOOK_SECRET`), and `HALOPSA_PLAYBOOKS_NOTE_OUTCOME_ID`. See [docs/SETUP.md](SETUP.md).

### Scenario A: Auto-learn recurring fixes from closed tickets

Out of the box, Ticket Playbooks enables the built-in `solution` kind (`min_count: 3`, `default_action: "private_note"`):

1. **Backfill historical tickets (dry run first):** Ask your AI client:
   > *"Preview learning Ticket Playbooks from the last 30 days of closed tickets (limit 50)."*

   Your client calls:
   ```json
   {
     "tool": "halopsa_playbooks_learn",
     "arguments": { "kind": "solution", "days_back": 30, "limit": 50, "dry_run": true }
   }
   ```
   Review the list, then run again with `"dry_run": false`.

2. **Ongoing automatic learning:** Every time a HaloPSA ticket receives a `Closed` webhook, the background worker analyzes the ticket + resolution notes, strips PII/secrets, and either creates a new playbook (`match_count = 1`) or increments an existing playbook in the same kind (`match_count = 2`, `3`, …).

3. **Automatic private "Likely Solution" note:** Once a playbook reaches `match_count >= 3` (or immediately if you set `status = "pinned"`), any matching `New Ticket Logged` event automatically receives an HTML-encoded **private, non-emailing** note on the ticket containing the playbook title, guidance, confidence, and playbook ID.

### Scenario B: Capture a repeatable SOP mid-ticket (Shared Mailbox Access)

When a technician or manager is helping resolve a standard request — such as a user or client point of contact requesting access to a shared mailbox — **three proactive layers** help turn that one-off conversation into a permanent Ticket Playbook:

1. **Zero-token `_playbooks` hint on `halopsa_get_ticket`:** When the AI reads ticket `#77` (*"Add Jane Doe to accounting@client.com shared mailbox"*), `halopsa_get_ticket` runs a fast PostgreSQL full-text search (0 extra LLM tokens) and attaches:
   ```json
   "_playbooks": {
     "matched_count": 0,
     "hint": "No Ticket Playbook matched yet. If this is a repeatable investigation or procedure, offer to save it with halopsa_playbook_upsert."
   }
   ```
2. **Proactive suggestion in chat:** Guided by MCP session instructions, the AI assistant asks the tech/manager whether they'd like to save the shared-mailbox approval and tooling checklist so future shared mailbox tickets automatically get it as a private note.
3. **Structured capture via `capture_playbook` or `halopsa_playbook_upsert`:** Invoke the `capture_playbook` prompt (e.g. `ticket_id=77`, `kind=procedure`) or ask the assistant directly:
   > *"Save this shared mailbox process as a pinned procedure playbook so future tickets get the checklist automatically."*

   Your client calls:
   ```json
   {
     "tool": "halopsa_playbook_upsert",
     "arguments": {
       "kind": "procedure",
       "title": "Add User to Shared Mailbox",
       "problem_summary": "End user or client point of contact requests granting a user access to a shared mailbox.",
       "guidance": "1. Verify approval from the client's authorized point of contact (do not grant solely on an end-user request).\n2. Confirm required permissions: Full Access (with or without AutoMapping) and/or Send As / Send on Behalf.\n3. Apply permissions in Exchange Admin Center or Exchange Online PowerShell.\n4. Confirm propagation and notify the requester.",
       "action_mode": "private_note",
       "status": "pinned",
       "tags_csv": "exchange,shared-mailbox,m365,access"
     }
   }
   ```
   Because `status` is `"pinned"`, the very next matching ticket immediately gets this private checklist note without waiting for 3 closed observations.

### Scenario C: Trigger an external skill runner for pre-action investigations (Email Quarantine Release)

Some tickets need live checks against **other** systems (email security gateways, M365 Defender, EDR, SIEM, RMM) before a tech acts — without hardcoding vendor integrations into `halopsa-mcp`.

Here's how an MSP wires a **Quarantine Release Investigation** using **Ticket Playbooks + Open Automation Backbone**:

1. **Define an `on_demand` trigger** in `HALOPSA_TRIGGERS_FILE` (see [`docs/triggers.example.json`](triggers.example.json)):
   ```json
   {
     "triggers": [
       {
         "name": "playbook-investigation-runner",
         "on_demand": true,
         "target_url": "https://runner.example.com/events",
         "signing_secret_env": "RUNNER_SIGNING_SECRET",
         "skill": "quarantine-release-investigation"
       }
     ]
   }
   ```
   Because `"on_demand": true` is set, this trigger **never** fires on raw HaloPSA webhooks or cron schedules — only when a matching Ticket Playbook (or explicit `halopsa_trigger_fire`) invokes it.

2. **Enable the `investigation` kind** in `HALOPSA_PLAYBOOKS_CONFIG_FILE` (see [`docs/playbooks.example.json`](playbooks.example.json)) and pin the playbook via `halopsa_playbook_upsert`:
   ```json
   {
     "tool": "halopsa_playbook_upsert",
     "arguments": {
       "kind": "investigation",
       "title": "Email Quarantine Release Investigation",
       "problem_summary": "User asks to release a quarantined email; requires verification before release.",
       "guidance": "Verify SPF/DKIM/DMARC, sender domain age, links/attachments, and quarantine reason before releasing.",
       "action_mode": "trigger",
       "trigger_name": "playbook-investigation-runner",
       "status": "pinned",
       "tags_csv": "quarantine,email,security"
     }
   }
   ```

3. **What happens on the next quarantine release ticket:**
   1. HaloPSA fires `New Ticket Logged` → `halopsa-mcp` matches the pinned `investigation` playbook.
   2. `halopsa-mcp` dispatches an HMAC-SHA256–signed **CloudEvents 1.0** webhook to `https://runner.example.com/events` with `record_id`, `skill: "quarantine-release-investigation"`, and `metadata.matched_playbook`.
   3. Your external runner verifies the HMAC signature, exchanges its `client_credentials` at `POST /token`, calls `halopsa_get_ticket` to fetch full ticket details and custom fields, runs your company's investigation skill & email security connectors, and calls `halopsa_add_action` (private note with findings + release/deny recommendation) and/or `halopsa_workflow_proposal_create` (optional routing proposal).
   4. When the tech closes the ticket, the `Closed` webhook increments the playbook's `match_count` in PostgreSQL.

### Scenario D: Custom Dispatch & Scheduling playbooks

Use [`docs/playbooks.example.json`](playbooks.example.json) as a template to enable additional open-ended kinds:

- **`dispatch` (`default_action: "proposal"`):** Learns recurring team/category/priority routing and stores structured routing fields in `metadata_json` (e.g. `{"team":"Network","category_1":"Infrastructure>VPN","priority_id":3}`). Matching tickets automatically get a human-approved `WF-XXXXXX` proposal.
- **`scheduling` (`default_action: "private_note"`):** Captures typical durations (`{"estimated_minutes": 45}`), prerequisites, and prep checklists for onsite installs or maintenance windows and posts a private dispatcher brief.
- **Any custom kind:** Add any kind name your MSP needs (`onboarding`, `offboarding`, `escalation`, `backup-alert`) with `scope: "tenant"` or `scope: "client"` (client-specific SOPs).

### Managing & tuning playbooks over time

- **Inspect catalog:** Ask *"Show me our active Ticket Playbooks"* (`halopsa_playbooks_list` or read resource `halopsa://playbooks/catalog`).
- **Test matching before pinning:** Call `halopsa_playbook_match` with `ticket_id` (and optional `use_ai: true`) or free-text `query`.
- **Pause or retire a playbook:** Call `halopsa_playbook_upsert` with `id` and `status: "disabled"`, or remove it with `halopsa_playbook_delete`.

---

## 2. Open Automation Backbone — Connect HaloPSA to Any Skill Runner or Scheduler

The **Open Automation Backbone** lets you connect HaloPSA to **n8n**, **Azure Functions**, **GitHub Actions**, **Claude/OpenAI/Copilot agent runners**, or any HTTPS service without hardcoding workflows inside `halopsa-mcp`.

### Trigger types: Event, Cron, and On-Demand

Configure all three in `HALOPSA_TRIGGERS_FILE` (full schema in [`docs/INTEROP-SPEC.md`](INTEROP-SPEC.md) and [`docs/triggers.example.json`](triggers.example.json)):

| Trigger type | When it fires | Typical MSP use |
|--------------|---------------|-----------------|
| **Event** (`events: ["New Ticket Logged"]` + optional `conditions`) | When a matching HaloPSA webhook arrives (conditions verified against fresh HaloPSA ticket data) | Security alert triage, VIP client notifications, automated intake enrichment |
| **Cron** (`schedule: "0 8 * * 1-5"`, optional `timezone: "America/Los_Angeles"`) | On a 5-field cron schedule managed inside `halopsa-mcp` (Redis-deduped across replicas) | Morning SLA breach sweeps, stale-ticket nudges, weekly client health digests |
| **On-Demand** (`on_demand: true`) | Only when fired by a matching **Ticket Playbook** (`action_mode: "trigger"`) or `halopsa_trigger_fire` | Targeted pre-action investigations (quarantine release, suspicious login, account lockout) |

### Testing a trigger safely before going live

1. List all configured triggers (secrets are always redacted, cron schedules show next UTC run time):
   ```json
   { "tool": "halopsa_triggers_list", "arguments": {} }
   ```
2. Preview the exact CloudEvents 1.0 payload without sending anything (`dry_run` defaults to `true`):
   ```json
   {
     "tool": "halopsa_trigger_fire",
     "arguments": { "name": "playbook-investigation-runner", "record_id": 42, "dry_run": true }
   }
   ```
3. Send a live test event once your receiver is ready:
   ```json
   {
     "tool": "halopsa_trigger_fire",
     "arguments": { "name": "playbook-investigation-runner", "record_id": 42, "dry_run": false }
   }
   ```

### Headless runner authentication & safe write-back

Enable `MCP_CLIENT_CREDENTIALS_ENABLED=true` and `HALOPSA_PROPOSALS_ENABLED=true`:

1. **Verify signature:** Check `X-HaloPsaMcp-Timestamp` (within 5 min) and `X-HaloPsaMcp-Signature: v1=<hmac-sha256>` over `"{timestamp}.{raw_body}"` (reference implementations in Python, TypeScript, C#, and PowerShell are in [`docs/INTEROP-SPEC.md`](INTEROP-SPEC.md)).
2. **Fetch an MCP bearer token:** `POST /token` with `grant_type=client_credentials&resource=https://mcp.example.com/mcp` using Basic auth (`MCP_SERVICE_CLIENT_ID:MCP_SERVICE_CLIENT_SECRET`).
3. **Read authoritative context:** Call `halopsa_get_ticket`, `halopsa_list_actions`, `halopsa_get_client`, etc. (outbound CloudEvents intentionally carry IDs only — never raw ticket PII).
4. **Write back safely:**
   - Post a private, non-emailing note via `halopsa_add_action` (`hidden_from_user: true`, `send_email: false`).
   - Or submit a validated, human-approved change via `halopsa_workflow_proposal_create` (pass `event_id` for idempotency so retries never duplicate proposals).

---

## 3. Multi-Provider AI Workflow Worker & Human-in-the-Loop Proposals

If you want embedded rule-based AI triage inside `halopsa-mcp` itself (without running a separate external runner), enable `HALOPSA_WORKFLOW_ENABLED=true`.

### Authoring rules and choosing a model provider

1. Set `HALOPSA_WORKFLOW_PROVIDER` to `anthropic`, `openai`, `azure-openai`, `github-models`, `gemini`, or `openai-compatible` (see [README.md#workflow-worker](../README.md#workflow-worker) for provider defaults and API key env vars).
2. Copy [`docs/workflow-rules.example.json`](workflow-rules.example.json) and tailor each rule's `events`, `conditions`, `prompt`, `allowed_tools` (must include `propose_changes`), and per-rule `model` / `effort` (for example, a fast/cheap model for intake categorization and a stronger model for duplicate/outage correlation or escalation summaries).

### Reviewing and approving `WF-XXXXXX` proposals

Every proposal (whether created by the embedded workflow worker, a `proposal`-mode Ticket Playbook, or an external runner calling `halopsa_workflow_proposal_create`) is stored with a short code (`WF-ABC234`) and a SHA-256 `content_hash`.

Two ways to approve or reject:

1. **Directly on the HaloPSA ticket:** Add a **private (hidden) note** whose entire text is:
   ```text
   approve WF-ABC234
   ```
   or:
   ```text
   reject WF-ABC234 wrong team
   ```
2. **From any MCP client (Claude, ChatGPT, Copilot):** Invoke the built-in **`review_proposals`** prompt, or ask:
   > *"List my pending workflow proposals and walk me through approving them."*

   The client lists pending proposals (`halopsa_workflow_proposals_list`), shows you the exact proposed changes and `content_hash`, and executes approved ones atomically and exactly once (`halopsa_workflow_proposal_approve`). Draft replies are **never** emailed automatically — they remain in the note for a human to review and send.

---

## 4. Daily Tech Workflows on the Complete MCP Surface

### Using the 9 built-in MCP prompts

Most MCP clients expose server prompts via a slash menu or prompt picker (automatically filtered to the deployment's enabled toolsets):

| When you want to… | Use prompt | Example ask |
|-------------------|------------|-------------|
| Start your shift | `my_queue` | *"Run my_queue for today and highlight SLA risks."* |
| Triage an incoming ticket | `triage_ticket` | *"Run triage_ticket on #24211."* |
| Work through webhook alerts | `triage_inbox` | *"Run triage_inbox for new ticket events."* |
| Review AI / runner proposals | `review_proposals` | *"Run review_proposals for ticket #24211."* |
| Draft a customer update | `draft_reply` | *"Run draft_reply on #24211 with a concise tone."* |
| Escalate or hand off a shift | `handoff_summary` | *"Run handoff_summary on #24211."* |
| Prep for a QBR / client review | `client_health_check` | *"Run client_health_check for client #10."* |
| Document a solved issue | `draft_kb_article` | *"Run draft_kb_article on #24211."* |
| Save a repeatable process | `capture_playbook` | *"Run capture_playbook for #77 (kind=procedure)."* |

### Safe ticket mutations (no accidental emails or broken statuses)

You don't need to worry about HaloPSA's usual API footguns when asking your AI assistant to update tickets:

- **Private notes stay silent:** `halopsa_add_action` defaults to `hidden_from_user=true`, `send_email=false`, and preserves the ticket's current status so adding a note never accidentally emails a customer, pauses an SLA, or reopens a closed ticket.
- **Explicit status transitions:** When closing or reopening a ticket, ask for the status change explicitly — `halopsa_add_action` sends `new_status_id` and reads the ticket back to confirm HaloPSA's workflow actually allowed the transition (`status.applied=true`).
- **Pre-checking mandatory fields:** Before creating a ticket or adding an action on an unfamiliar workflow, your assistant can inspect `halopsa_get_ticket_type` or `halopsa_get_outcome` so mandatory fields and valid category strings are populated on the first try.

### Reporting SQL without guessing table names

For counts, SLA trends, ticket volume by client, or CSAT analysis, follow the 3-step reporting loop:

1. **Orient:** `halopsa_get_schema` (gives live status/agent IDs and starter SQL) or `halopsa_db_catalog` (drill domains → tables → columns across 845 HaloPSA tables without flooding context).
2. **Inspect joins:** `halopsa_db_reference` (or read `halopsa://schema/erd/{domain}`) for Mermaid ERDs.
3. **Query safely:** `halopsa_query` runs guarded read-only `SELECT` / `WITH … SELECT` queries in UTC (remember `TOP N` whenever using `ORDER BY`).

> *"Use halopsa_get_schema and halopsa_query to show the top 10 clients by closed ticket count over the last 30 days, along with average CSAT score from the feedback table."*

### Reaching any HaloPSA REST endpoint via the Raw API catalog

When you need a HaloPSA endpoint that doesn't have a dedicated typed tool (for example, inspecting custom schedules, suppliers, or specialized integrations):

1. **Search the instance's live OpenAPI catalog:** `halopsa_api_search` (`query: "supplier"`).
2. **Inspect exact fields & risk tier:** `halopsa_api_describe` (`op: "GET /Supplier"`).
3. **Read safely:** `halopsa_api_get` (secret-like fields are automatically redacted to `[redacted]`).
4. **Write with guardrails:** `halopsa_api_invoke` validates top-level body fields against your HaloPSA version's OpenAPI schema; `side-effect` (including any write setting a send/email flag), `admin`, and `destructive` operations require the user's confirmation: a native MCP form elicitation prompt when your client supports it, otherwise a two-step dry-run + single-use confirmation token (refused instead when `HALOPSA_REQUIRE_HUMAN_CONFIRMATION=true`).
