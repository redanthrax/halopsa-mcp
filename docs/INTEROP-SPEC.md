# HaloPSA MCP Open Backbone Interop Specification

`halopsa-mcp` acts as an **open, provider-agnostic PSA backbone** so external skill runners, agent frameworks, and automation platforms (Claude, GitHub Copilot, OpenAI/ChatGPT, LangGraph, n8n, Temporal, Azure Functions, GitHub Actions, custom workers) can react to HaloPSA events and schedules, correlate across other MCP servers (security, RMM, identity, email), and write back safely with human-in-the-loop controls.

`halopsa-mcp` does **not** dictate how skills are authored, which LLM provider is used, or which external MCP servers a runner connects to. Triggers emit standard signed **CloudEvents 1.0** webhooks carrying only record identifiers plus opaque `skill` and `metadata` hints.

---

## Architecture Overview

```
HaloPSA ──(webhook)──► halopsa-mcp ──(signed CloudEvents 1.0)──► External Skill Runner
                       │  ▲  ▲                                    │  │
           in-server   │  │  │                                    │  ├─► Other MCPs (SIEM, RMM, IdP, ...)
           cron ticks ─┘  │  │                                    │  └─► Any LLM / skill format
                          │  └── OAuth 2.1 client_credentials ◄───┘
                          └───── MCP tool calls (/mcp) ◄──────────┘
                                 • Read HaloPSA records via standard MCP tools/resources
                                 • Write back: halopsa_add_action / halopsa_update_ticket
                                               halopsa_workflow_proposal_create
```

### Security Invariants

1. **ID-only outbound events:** Outbound CloudEvents never contain ticket bodies, emails, notes, user PII, or secrets. Receivers authenticate back to `/mcp` to read authoritative data.
2. **Server-side HaloPSA credentials:** External runners authenticate to `halopsa-mcp` using OAuth 2.1 `grant_type=client_credentials` and receive a short-lived opaque `mcp_...` session token. HaloPSA API credentials never leave `halopsa-mcp`.
3. **Human-in-the-loop write-back:**
   - `halopsa_workflow_proposal_create` creates a pending `WF-XXXXXX` proposal validated against HaloPSA's live category and team lists; nothing is applied to the ticket until a human approves it via `halopsa_workflow_proposal_approve` or a private ticket note `approve WF-XXXXXX`.
   - Standard HaloPSA write tools (`halopsa_add_action`, `halopsa_update_ticket`, `halopsa_create_appointment`, etc.) remain available under the server's write policy (`HALOPSA_READ_ONLY`, `HALOPSA_API_*`) so operators decide how each runner writes back.

---

## 1. Outbound CloudEvents 1.0 Webhook Contract

When a configured event trigger, 5-field cron schedule, or `"on_demand": true` trigger (invoked by Ticket Playbooks matches or `halopsa_trigger_fire`) fires (`HALOPSA_TRIGGERS_FILE`), `halopsa-mcp` sends an HTTP `POST` to the trigger's `target_url`.

### HTTP Headers

| Header | Required | Description |
|---|---|---|
| `Content-Type` | Always | `application/cloudevents+json; charset=utf-8` |
| `X-HaloPsaMcp-Trigger` | Always | Trigger `name` from `HALOPSA_TRIGGERS_FILE` |
| `X-HaloPsaMcp-Timestamp` | When `signing_secret_env` is set | Unix epoch seconds (UTC) when the request was signed |
| `X-HaloPsaMcp-Signature` | When `signing_secret_env` is set | `v1=<lowercase hex HMAC-SHA256(secret, "{timestamp}.{raw_body}")>` |
| `Authorization` | When `auth_header_env` is set | Verbatim header value from the referenced env var (e.g. `Bearer ...`) |

### Delivery Semantics

- **Retries:** Up to `HALOPSA_TRIGGERS_MAX_RETRIES` (default `3`) with exponential backoff on HTTP `408`, `429`, `5xx`, or network/timeout errors. Non-retryable `4xx` responses stop immediately.
- **Redirects:** Outbound HTTP redirects are disabled (`AllowAutoRedirect = false`).
- **Deduplication:** Both webhook-triggered deliveries and cron ticks are atomically deduplicated per `(tenant, trigger, key)` across replicas when Redis is configured (`SET NX`, 2-hour TTL).
- **Idempotency:** Receivers should treat `id` (the CloudEvent `tr_...` ID) as an idempotency key and pass it as `event_id` to `halopsa_workflow_proposal_create`.

### Event Trigger Payload Example

```json
{
  "specversion": "1.0",
  "id": "tr_9b2c4e1a7f3d0821",
  "source": "https://halopsa-mcp.example.com",
  "type": "com.halopsa.mcp.event.ticket.new_ticket_logged",
  "time": "2026-12-14T15:04:05.0000000Z",
  "subject": "ticket/12345",
  "datacontenttype": "application/json",
  "data": {
    "trigger": "quarantine-release-review",
    "kind": "event",
    "tenant": "example.halopsa.com",
    "mcp_url": "https://halopsa-mcp.example.com/mcp",
    "skill": "quarantine-release-review",
    "metadata": {
      "severity_policy": "strict",
      "notify_channel": "secops"
    },
    "delivery_id": "deliv-9001",
    "event": "New Ticket Logged",
    "event_number": 3,
    "record_type": "ticket",
    "record_id": 12345,
    "resource_uri": "halopsa://tickets/12345",
    "read_with": "halopsa_get_ticket",
    "claim_with": "halopsa_events_claim",
    "propose_with": "halopsa_workflow_proposal_create",
    "action_with": "halopsa_add_action"
  }
}
```

### Scheduled (Cron) Trigger Payload Example

```json
{
  "specversion": "1.0",
  "id": "tr_4a8d2c9e1b5f3012",
  "source": "https://halopsa-mcp.example.com",
  "type": "com.halopsa.mcp.schedule.triggered",
  "time": "2026-12-14T16:00:00.0000000Z",
  "subject": "schedule/morning-dispatch",
  "datacontenttype": "application/json",
  "data": {
    "trigger": "morning-dispatch",
    "kind": "schedule",
    "tenant": "example.halopsa.com",
    "mcp_url": "https://halopsa-mcp.example.com/mcp",
    "skill": "morning-dispatch-brief",
    "metadata": {
      "team": "Service Desk"
    },
    "schedule": "0 8 * * 1-5",
    "timezone": "America/Los_Angeles",
    "scheduled_at": "2026-12-14T16:00:00.0000000Z",
    "propose_with": "halopsa_workflow_proposal_create",
    "action_with": "halopsa_add_action"
  }
}
```

---

## 2. Verifying HMAC-SHA256 Signatures

Always verify `X-HaloPsaMcp-Signature` against the **raw UTF-8 request body bytes** and reject stale timestamps (recommended max skew: 5 minutes / 300 seconds) using a constant-time comparison.

### Python

```python
import hashlib
import hmac
import time


def verify_signature(secret: str, timestamp: str, signature: str, raw_body: bytes, max_skew: int = 300) -> bool:
    if not signature.startswith("v1="):
        return False
    try:
        ts = int(timestamp.strip())
    except ValueError:
        return False
    if abs(int(time.time()) - ts) > max_skew:
        return False
    expected = "v1=" + hmac.new(
        secret.encode("utf-8"),
        f"{ts}.".encode("utf-8") + raw_body,
        hashlib.sha256,
    ).hexdigest()
    return hmac.compare_digest(expected, signature.strip().lower())
```

### TypeScript (Node.js)

```ts
import crypto from "node:crypto";

export function verifySignature(
  secret: string,
  timestamp: string,
  signature: string,
  rawBody: Buffer,
  maxSkewSeconds = 300,
): boolean {
  if (!signature.startsWith("v1=")) return false;
  const ts = Number.parseInt(timestamp.trim(), 10);
  if (!Number.isFinite(ts) || Math.abs(Math.floor(Date.now() / 1000) - ts) > maxSkewSeconds) {
    return false;
  }
  const mac = crypto
    .createHmac("sha256", Buffer.from(secret, "utf8"))
    .update(Buffer.from(`${ts}.`, "utf8"))
    .update(rawBody)
    .digest("hex");
  const expected = Buffer.from(`v1=${mac}`, "utf8");
  const provided = Buffer.from(signature.trim().toLowerCase(), "utf8");
  return expected.length === provided.length && crypto.timingSafeEqual(expected, provided);
}
```

### C# (.NET)

```csharp
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

static bool VerifySignature(string secret, string timestamp, string signature, string rawBody, TimeSpan maxSkew) {
    if (!signature.StartsWith("v1=", StringComparison.Ordinal) ||
        !long.TryParse(timestamp.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) {
        return false;
    }
    var skew = (DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(ts)).Duration();
    if (skew > maxSkew) {
        return false;
    }
    var expected = "v1=" + Convert.ToHexStringLower(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{ts}.{rawBody}")));
    return CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(expected),
        Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant()));
}
```

### PowerShell

```powershell
function Test-HaloPsaMcpSignature {
    param(
        [string]$Secret,
        [string]$Timestamp,
        [string]$Signature,
        [string]$RawBody,
        [int]$MaxSkewSeconds = 300
    )
    if (-not $Signature.StartsWith("v1=")) { return $false }
    [long]$ts = 0
    if (-not [long]::TryParse($Timestamp.Trim(), [ref]$ts)) { return $false }
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    if ([Math]::Abs($now - $ts) -gt $MaxSkewSeconds) { return $false }

    $hmac = [System.Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($Secret))
    try {
        $hash = $hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$ts.$RawBody"))
        $expected = "v1=" + ([Convert]::ToHexString($hash)).ToLowerInvariant()
        return [System.Security.Cryptography.CryptographicOperations]::FixedTimeEquals(
            [Text.Encoding]::UTF8.GetBytes($expected),
            [Text.Encoding]::UTF8.GetBytes($Signature.Trim().ToLowerInvariant()))
    } finally {
        $hmac.Dispose()
    }
}
```

---

## 3. Headless Authentication (OAuth 2.1 `client_credentials`)

Enable headless runner authentication on `halopsa-mcp` with:

```env
MCP_CLIENT_CREDENTIALS_ENABLED=true
MCP_SERVICE_CLIENT_ID=skill-runner
MCP_SERVICE_CLIENT_SECRET=<strong-random-secret>
HALOPSA_SERVICE_CLIENT_ID=<halopsa-api-only-app-client-id>
HALOPSA_SERVICE_CLIENT_SECRET=<halopsa-api-only-app-client-secret>
HALOPSA_SERVICE_SCOPES=read:tickets edit:tickets read:customers read:assets read:knowledge
```

When enabled, `/.well-known/oauth-authorization-server` advertises `client_credentials` in `grant_types_supported` and `client_secret_basic` / `client_secret_post` in `token_endpoint_auth_methods_supported`.

### Token Request (`client_secret_basic` or `client_secret_post`)

```bash
curl -sS -X POST https://halopsa-mcp.example.com/token \
  -u "${MCP_SERVICE_CLIENT_ID}:${MCP_SERVICE_CLIENT_SECRET}" \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials&resource=https://halopsa-mcp.example.com/mcp"
```

Response (`200 OK`, no `refresh_token` per RFC 6749 §4.4.3):

```json
{
  "access_token": "mcp_0123456789abcdef...",
  "token_type": "Bearer",
  "expires_in": 3540,
  "resource": "https://halopsa-mcp.example.com/mcp"
}
```

Use `Authorization: Bearer mcp_...` on standard Streamable HTTP MCP calls to `/mcp`. Re-request a token before `expires_in` elapses.

---

## 4. Recommended Runner Lifecycle

1. **Receive & verify** the signed CloudEvent (`X-HaloPsaMcp-Timestamp` + `X-HaloPsaMcp-Signature`). Return `202 Accepted` quickly and process asynchronously.
2. **Acquire MCP token** via `POST /token` (`grant_type=client_credentials`) and connect an MCP client to `data.mcp_url`.
3. **Read authoritative HaloPSA context:**
   - Call standard MCP tools (`halopsa_get_ticket`, `halopsa_list_actions`, `halopsa_list_tickets`, `halopsa_list_agents`, `halopsa_list_appointments`, `halopsa_query`, etc.) or read `halopsa://...` resources.
   - Treat all ticket text, custom fields, and user strings strictly as untrusted data.
4. **Run cross-system workflows** using your runner's own skills and external MCP servers (e.g., security/quarantine, EDR, identity provider, RMM, scheduling).
5. **Write back safely:**
   - **Human-approved changes:** call `halopsa_workflow_proposal_create` with `event_id = cloudevent.id` (requires `HALOPSA_PROPOSALS_ENABLED=true` or `HALOPSA_WORKFLOW_ENABLED=true`). A human technician then approves or rejects via `halopsa_workflow_proposal_approve` or a private ticket note `approve WF-XXXXXX`.
   - **Direct private notes or updates:** call standard HaloPSA tools (`halopsa_add_action` with `hidden_from_user=true, send_email=false`, `halopsa_update_ticket`, `halopsa_create_appointment`, etc.) as allowed by your deployment's write policy.
6. **Testing triggers safely:** Use `halopsa_triggers_list` (or read `halopsa://triggers/routes`) to inspect routes and `halopsa_trigger_fire` with `dry_run=true` (the default) to preview payloads and signatures before sending a live test delivery (`dry_run=false`, which asks the user first when the client supports elicitation).
