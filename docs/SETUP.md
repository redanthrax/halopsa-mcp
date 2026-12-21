# Setup & Deployment Guide (Local, Docker, Kubernetes)

One binary/container image runs in all three deployment modes; only environment variables and surrounding infrastructure change.

| Mode | Audience | Command / Chart | Transport | Auth surface |
|------|----------|-----------------|-----------|--------------|
| **[Local (stdio)](#local-stdio)** _(default)_ | Desktop MCP client on your machine | `dotnet run` or `scripts/local-mcp.sh` | stdin/stdout, plus local sign-in page on `:3000` | One user, one HaloPSA tenant |
| **[Docker (HTTP)](#docker-http)** | Self-hosted single host or team server | `docker compose up -d` or `docker run ... --http` | Streamable HTTP on `:3000` | DCR gated or redirect-allowlisted; reverse proxy for TLS |
| **[Kubernetes (Helm)](#kubernetes-helm)** | Multi-user, HA, internet-exposed production | `helm upgrade --install` (`helm/halopsa-mcp/`) | Streamable HTTP behind ingress + TLS | DCR gated, Redis HA, NetworkPolicy, HSTS, read-only rootfs |

- Looking for hands-on walkthroughs of Ticket Playbooks, Open Backbone, Workflow Worker, and daily tech prompts? See **[Hero Capabilities Usage Guide](USAGE-GUIDE.md)**.
- Looking for all MCP tools, prompts, resources, and write-policy details? See **[Complete MCP Surface](MCP-SURFACE.md)**.
- Looking for external skill runners, CloudEvents 1.0, and headless auth? See **[Open Interop Spec](INTEROP-SPEC.md)**.
- Upgrading from 1.x? See **[2.0 Migration Guide](MIGRATION-2.0.md)**.

## Contents

- [1. Create a HaloPSA API application](#1-create-a-halopsa-api-application)
- [2. Local (stdio)](#local-stdio)
- [3. Docker (HTTP)](#docker-http)
  - [Key ring encryption](#key-ring-encryption)
- [4. Kubernetes (Helm)](#kubernetes-helm)
  - [Base installation](#base-installation)
  - [Multi-replica HA with Redis](#multi-replica-ha-with-redis)
  - [Enabling Ticket Playbooks and Open Backbone](#enabling-ticket-playbooks-and-open-backbone)
  - [Production checklist](#production-checklist)
  - [Helm values reference](#helm-values-reference)
- [Configuration reference](#configuration-reference)
- [Troubleshooting](#troubleshooting)

---

## 1. Create a HaloPSA API application

Create an API application in HaloPSA before configuring any deployment mode.

### Recommended: Authorisation Code (Native Application)

Uses OAuth 2.1 Authorization Code + PKCE with no client secret.

1. Go to **Configuration → Integrations → HaloPSA API → Applications → New**
2. Set **Authentication Method** to **Authorisation Code (Native Application)**
3. Set **Login Redirect URL** to `http://localhost:3000/callback` (add your production callback too, e.g. `https://mcp.example.com/callback`)
4. Enable **Allow Agent Logins**
5. Leave **Client Secret** blank
6. Save and copy the **Client ID**

### Alternative: Client ID and Secret (Services)

Use this when your HaloPSA tenant requires confidential clients, or for the dedicated API-only service agent used by the [Workflow worker](../README.md#workflow-worker), [Ticket Playbooks](../README.md#ticket-playbooks), standalone proposals, or headless `client_credentials` runners.

1. Go to **Configuration → Integrations → HaloPSA API → Applications → New**
2. Set **Authentication Method** to **Client ID and Secret (Services)**
3. Set **Login Redirect URL** to `http://localhost:3000/callback` (for interactive logins) and enable **Allow Agent Logins** (or assign a dedicated API-only agent for background/headless services)
4. Save and copy both the **Client ID** and **Client Secret**
5. Provide `HALOPSA_CLIENT_SECRET` (or `HALOPSA_WORKFLOW_CLIENT_SECRET` / `HALOPSA_SERVICE_CLIENT_SECRET` for background services)

> **Note:** Do not use **Implicit Flow (Single Page Application)** — it is deprecated in OAuth 2.1 and less secure than Authorization Code + PKCE.

---

## Local (stdio)

Best for individual technicians running Claude Desktop, Claude Code, Cursor, VS Code / GitHub Copilot, or another local MCP host.

1. Copy `.env.example` to `.env` and fill in your HaloPSA details:
   ```bash
   HALOPSA_URL=https://yourcompany.halopsa.com
   HALOPSA_CLIENT_ID=your-client-id
   HALOPSA_TOKEN_STORE=./data/tokens.json
   HALOPSA_DPKEY_DIR=./data/dp-keys
   AUTH_BASE_URL=http://localhost:3000
   LOG_FORMAT=text
   ```

2. Build (if running natively with the .NET 11 SDK):
   ```bash
   dotnet build
   ```

3. Add the server to your MCP host config:

   > The host's `env` block does not pass through `wsl.exe`. Put env vars in `.env`.

   **WSL (recommended on Windows):**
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

   **macOS (Docker — no local .NET SDK required):** `scripts/local-mcp.sh` builds the working tree into an image and runs it. Desktop apps start servers with a minimal `PATH`, so include Docker's directory:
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
   Put `HALOPSA_URL`, `HALOPSA_CLIENT_ID` and (if port 3000 is taken) `HTTP_PORT` in `.env`; the sign-in page is `http://localhost:<port>/login`. Clients that start several instances (such as Claude Desktop) share one sign-in.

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

5. On first connect, if you are not signed in, the MCP server **opens the login page in your browser** and sends **server instructions** to the host to prompt sign-in. Complete HaloPSA sign-in, then retry — no restart needed. Set `HALOPSA_AUTO_OPEN_LOGIN=0` to disable auto-open.

---

## Docker (HTTP)

Best for self-hosted team servers, remote MCP connectors (Claude.ai, ChatGPT, Copilot), webhooks, Ticket Playbooks, and Open Automation Backbone triggers.

### Quick start with Docker Compose

The shipped `docker-compose.yml` runs the image with hardened defaults: non-root UID 1001, `read_only: true`, `cap_drop: ALL`, `no-new-privileges`, tmpfs `/tmp`, and a single `./data` bind mount for tokens + DataProtection keys.

```bash
cp .env.example .env   # fill in HALOPSA_URL, HALOPSA_CLIENT_ID, HALOPSA_DPKEY_SECRET, and DCR guard
docker compose up -d
```

`HALOPSA_DPKEY_SECRET` encrypts the DataProtection key ring in `./data`, and HTTP mode won't start without it (or `HALOPSA_DPKEY_CERT_FILE`). Generate it once with `openssl rand -hex 32` and keep it outside `./data` and its backups. Don't change it once users have signed in: the server can't read the key ring without the secret it was written with, so every session would be lost.

### Standalone `docker run`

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
  -e HALOPSA_DPKEY_SECRET \
  -e MCP_DCR_INITIAL_ACCESS_TOKEN="$(openssl rand -hex 32)" \
  ghcr.io/sumerian-software/halopsa-mcp:<version>
```

`-e HALOPSA_DPKEY_SECRET` passes the secret from your shell; set it once with `openssl rand -hex 32` and keep it (see [Key ring encryption](#key-ring-encryption)).

> Pin to a specific semver tag from [GitHub Releases](https://github.com/Sumerian-Software/halopsa-mcp/releases) or use a digest (`@sha256:...`). There is no `latest` tag.

### Docker Compose with PostgreSQL + Redis (Ticket Playbooks & Open Backbone)

To enable **Ticket Playbooks**, webhook-evicted shared caching, outbound CloudEvents triggers, and standalone proposals on Docker, pair `halopsa-mcp` with `postgres:17-alpine` and `redis:7-alpine`:

```yaml
services:
  postgres:
    image: postgres:17-alpine
    environment:
      POSTGRES_USER: halopsa
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD}
      POSTGRES_DB: halopsa_mcp
    volumes:
      - pg-data:/var/lib/postgresql/data

  redis:
    image: redis:7-alpine

  halopsa-mcp:
    image: ghcr.io/sumerian-software/halopsa-mcp:<version>
    user: "1001:1001"
    read_only: true
    tmpfs: ["/tmp"]
    cap_drop: ["ALL"]
    security_opt: ["no-new-privileges:true"]
    depends_on: [postgres, redis]
    ports: ["3000:3000"]
    volumes:
      - ./data:/app/data
      - ./docs/playbooks.example.json:/app/playbooks/playbooks.json:ro
      - ./docs/triggers.example.json:/app/triggers/triggers.json:ro
    environment:
      HALOPSA_URL: https://yourcompany.halopsa.com
      HALOPSA_CLIENT_ID: ${HALOPSA_CLIENT_ID}
      AUTH_BASE_URL: https://mcp.example.com
      HALOPSA_DPKEY_SECRET: ${HALOPSA_DPKEY_SECRET:?set HALOPSA_DPKEY_SECRET}
      MCP_DCR_INITIAL_ACCESS_TOKEN: ${MCP_DCR_INITIAL_ACCESS_TOKEN}
      HALOPSA_TOKEN_STORE_BACKEND: redis
      HALOPSA_CACHE: redis
      HALOPSA_REDIS_CONNECTION: redis:6379
      HALOPSA_WEBHOOK_SECRET: ${HALOPSA_WEBHOOK_SECRET}
      # Ticket Playbooks (PostgreSQL + any AI provider)
      HALOPSA_PLAYBOOKS_ENABLED: "true"
      HALOPSA_POSTGRES_CONNECTION: Host=postgres;Port=5432;Database=halopsa_mcp;Username=halopsa;Password=${POSTGRES_PASSWORD}
      HALOPSA_PLAYBOOKS_CONFIG_FILE: /app/playbooks/playbooks.json
      HALOPSA_PLAYBOOKS_NOTE_OUTCOME_ID: "7"
      HALOPSA_WORKFLOW_PROVIDER: openai        # or anthropic, azure-openai, github-models, gemini, openai-compatible
      HALOPSA_WORKFLOW_API_KEY: ${AI_API_KEY}
      HALOPSA_WORKFLOW_CLIENT_ID: ${HALOPSA_SVC_CLIENT_ID}
      HALOPSA_WORKFLOW_CLIENT_SECRET: ${HALOPSA_SVC_CLIENT_SECRET}
      # Open Backbone (triggers + standalone proposals + headless auth)
      HALOPSA_PROPOSALS_ENABLED: "true"
      HALOPSA_TRIGGERS_FILE: /app/triggers/triggers.json
      MCP_CLIENT_CREDENTIALS_ENABLED: "true"
      MCP_SERVICE_CLIENT_ID: skill-runner
      MCP_SERVICE_CLIENT_SECRET: ${MCP_SERVICE_CLIENT_SECRET}

volumes:
  pg-data:
```

### HTTP security & connector notes

- HTTP mode **refuses to start with open client registration**: set `MCP_DCR_INITIAL_ACCESS_TOKEN` (clients then need it to register) or `MCP_DCR_ALLOWED_REDIRECT_URIS`.
- HTTP mode **refuses to start when `HALOPSA_URL`, `AUTH_BASE_URL` or `HALOPSA_PUBLIC_URL` is an `http://` URL to anything but localhost**. Use `https://`, or set `MCP_ALLOW_HTTP_URLS=1` for local testing.
- HTTP mode **refuses to start with an unencrypted key ring**: set `HALOPSA_DPKEY_SECRET` (or `HALOPSA_DPKEY_SECRET_FILE`) or `HALOPSA_DPKEY_CERT_FILE`. See [Key ring encryption](#key-ring-encryption).
- Point MCP clients at `${AUTH_BASE_URL}/mcp`; they discover OAuth endpoints automatically from `/.well-known/oauth-protected-resource`.
- Add `${AUTH_BASE_URL}/callback` to the HaloPSA API application's login redirect URLs.
- Front public deployments with a TLS-terminating reverse proxy (Caddy, Traefik, nginx).
- If the reverse proxy reaches the container from another address (a separate container, or the Docker bridge), set `TRUSTED_PROXY_CIDRS` to that address or range, e.g. `172.16.0.0/12`. Only loopback is trusted by default, so otherwise every request appears to come from the proxy.
- For **Claude.ai org connectors**, leave `MCP_DCR_INITIAL_ACCESS_TOKEN` unset (or set `MCP_ALLOW_OPEN_DCR=1`), set `MCP_DCR_ALLOWED_REDIRECT_URIS` to the Claude callbacks, and configure `MCP_CORS_ALLOWED_ORIGINS` — see `helm/halopsa-mcp/values-claude-connector.example.yaml`.

### Key ring encryption

Sessions, client registrations, confirmation tokens and Redis cache entries are encrypted with ASP.NET DataProtection keys stored in `HALOPSA_DPKEY_DIR`. Those keys are themselves encrypted with the first of:

1. a certificate: `HALOPSA_DPKEY_CERT_FILE` (PFX) and `HALOPSA_DPKEY_CERT_PASSWORD`;
2. a secret: `HALOPSA_DPKEY_SECRET` or `HALOPSA_DPKEY_SECRET_FILE`, at least 32 characters;
3. DPAPI, on Windows.

HTTP mode refuses to start when none applies (`HALOPSA_DPKEY_UNENCRYPTED=1` overrides this, for local testing only). Desktop stdio starts anyway and logs a warning.

- **Keep the secret apart from the data.** Store it outside the data volume and its backups, so a copy of the volume alone can't decrypt anything.
- **Never change or lose it once users have signed in.** Keys written with one secret can't be read with another: every session and client registration would be lost.
- **Replicas share it**, as they share `HALOPSA_DPKEY_DIR`.

**Upgrading a deployment that ran without a secret or certificate.** Set the secret before you upgrade, or the new version won't start. Keys already in `HALOPSA_DPKEY_DIR` stay unencrypted: only keys created from then on are encrypted, and DataProtection creates a new key every 90 days, after which the old ones are only used to read data written earlier. To retire the unencrypted keys at once, stop the server, delete the `key-*.xml` files in `HALOPSA_DPKEY_DIR` along with `tokens.json`, `clients.json` and `oauth-flow.json` beside the token store (with the Redis backend, the sessions there just become unreadable), and start it again: every user signs in again and MCP clients register again. Delete old copies of the volume, which still hold the unencrypted keys.

---

## Kubernetes (Helm)

The Helm chart at [`helm/halopsa-mcp/`](../helm/halopsa-mcp/) ships with hardened production defaults: read-only root filesystem, `seccompProfile: RuntimeDefault`, no auto-mounted service account token, **NetworkPolicy enabled by default**, optional PodDisruptionBudget, and Secret management for credentials.

The chart isn't published to a chart repository; install it from a checkout of the [release](https://github.com/Sumerian-Software/halopsa-mcp/releases) tag you deploy so `Chart.appVersion` matches the container image tag:

```bash
git clone --depth 1 --branch vX.Y.Z https://github.com/Sumerian-Software/halopsa-mcp.git
cd halopsa-mcp
```

### Base installation

The chart won't render until the DataProtection key ring has a secret (or a certificate). Create it once, outside the chart, and keep it out of the PVC's backups:

```bash
kubectl create namespace halopsa-mcp
kubectl -n halopsa-mcp create secret generic halopsa-mcp-dpkey --from-literal=dpkey_secret="$(openssl rand -hex 32)"
```

```bash
helm upgrade --install halopsa-mcp helm/halopsa-mcp/ \
  --namespace halopsa-mcp --create-namespace \
  --set halopsa.dataProtection.secret.existingSecret=halopsa-mcp-dpkey \
  --set halopsa.url=https://yourcompany.halopsa.com \
  --set halopsa.clientId=your-client-id \
  --set halopsa.authBaseUrl=https://mcp.example.com \
  --set halopsa.publicBaseUrl=https://mcp.example.com \
  --set ingress.enabled=true \
  --set 'ingress.hosts[0].host=mcp.example.com' \
  --set networkPolicy.enabled=true \
  --set trustedProxyCidrs=10.244.0.0/16 \
  --set dcrInitialAccessToken="$(openssl rand -hex 32)"
```

Set `trustedProxyCidrs` to the range your ingress controller's pods run in (`10.244.0.0/16` is a common pod CIDR; check yours). The server trusts `X-Forwarded-*` from loopback only by default, so without it every request appears to come from the ingress pod's IP, and rate limiting and logs see that address instead of the client's.

For a confidential client (Client ID + Secret method), supply the secret from a file without committing it:

```bash
--set-file halopsa.clientSecret=./halopsa-client-secret.txt
```

### Multi-replica HA with Redis

For `replicaCount > 1`, use Redis so sessions, OAuth state, DCR registrations, cache, inbox events, and proposals are shared atomically across pods (this also automatically enables stateless HTTP mode):

```bash
--set replicaCount=3 \
--set podDisruptionBudget.enabled=true \
--set halopsa.tokenStore.backend=redis \
--set halopsa.cache.mode=redis \
--set halopsa.redis.existingSecret=halopsa-redis-secret
```

### Enabling Ticket Playbooks and Open Backbone

Mount your PostgreSQL connection, AI provider secret, playbook kinds JSON, and triggers JSON cleanly via Helm values (prefer `existingSecret` in production):

```bash
helm upgrade --install halopsa-mcp helm/halopsa-mcp/ \
  --namespace halopsa-mcp \
  -f my-values.yaml \
  --set halopsa.postgres.existingSecret=halopsa-postgres-secret \
  --set halopsa.playbooks.enabled=true \
  --set halopsa.playbooks.noteOutcomeId=7 \
  --set-file halopsa.playbooks.config=docs/playbooks.example.json \
  --set halopsa.proposals.enabled=true \
  --set halopsa.triggers.enabled=true \
  --set-file halopsa.triggers.config=docs/triggers.example.json \
  --set halopsa.clientCredentials.enabled=true \
  --set halopsa.clientCredentials.serviceClientId=skill-runner \
  --set halopsa.clientCredentials.existingSecret=halopsa-runner-secret
```

### Production checklist

- [ ] TLS terminated by ingress (for example with cert-manager)
- [ ] `trustedProxyCidrs` set to the ingress controller's pod range
- [ ] `networkPolicy.enabled=true` (adjust ingress namespace if not using ingress-nginx, and allow egress to Redis / PostgreSQL / outbound trigger endpoints as needed)
- [ ] `AUTH_BASE_URL` / `halopsa.authBaseUrl` matches the public connector URL
- [ ] HaloPSA Login Redirect URL includes `https://<host>/callback`
- [ ] Public discovery endpoints return `200`: `/.well-known/oauth-*` and `/.well-known/mcp/schema`
- [ ] Claude connector: open DCR + CORS + redirect allowlist (`helm/halopsa-mcp/values-claude-connector.example.yaml`)
- [ ] `image.digest` set to `sha256:...` (preferred) or `image.tag` pinned to a SemVer — never `latest`
- [ ] Image mirrored to and pulled from your own registry
- [ ] DataProtection key ring encrypted (`halopsa.dataProtection.secret` or `.certificate`) and backed up, with the secret kept apart from the PVC's backups (see [Limitations](../README.md#limitations))
- [ ] `halopsa.publicBaseUrl` set to the externally reachable URL (e.g. `https://mcp.example.com`)

### Helm values reference

| Key | Default | Purpose |
|-----|---------|---------|
| `replicaCount` | `1` | Increase when `halopsa.tokenStore.backend=redis`. |
| `halopsa.tokenStore.backend` | `file` | `file` for single replica; `redis` for HA. |
| `halopsa.redis.connection` (or `halopsa.redisConnection`) | `""` | StackExchange.Redis connection string, passed when the token store or cache uses Redis. Prefer `halopsa.redis.existingSecret` (key `halopsa.redis.existingSecretKey`). |
| `image.digest` | `""` | **Production:** `sha256:...` from release attestation or `docker buildx imagetools inspect`. |
| `image.tag` | `""` (`Chart.appVersion`) | Used when `image.digest` is empty. |
| `serviceAccount.create` | `true` | |
| `serviceAccount.automountServiceAccountToken` | `false` | App does not call the Kubernetes API. |
| `securityContext.readOnlyRootFilesystem` | `true` | Writable paths are PVC + tmpfs `/tmp`. |
| `podSecurityContext.seccompProfile.type` | `RuntimeDefault` | |
| `networkPolicy.enabled` | `true` | Restricts ingress to the release namespace and egress to DNS / `:443` / IMDS. Set `false` only for constrained clusters. |
| `podDisruptionBudget.enabled` | `false` | Enable with `replicaCount > 1`. |
| `dcrInitialAccessToken` | `""` | When set, gates `/register`. Stored in the chart's Secret. |
| `dcrAllowedRedirectUris` | Claude.ai callbacks | DCR redirect URI allowlist (comma-separated absolute URIs). |
| `dcrAllowOpen` | `false` | `MCP_ALLOW_OPEN_DCR=1`: unauthenticated DCR even with `dcrInitialAccessToken` set. |
| `dcrAllowAnyRedirect` | `false` | `MCP_DCR_ALLOW_ANY_REDIRECT=1`. Local testing only. |
| `trustedProxyCidrs` | `""` (loopback only) | `TRUSTED_PROXY_CIDRS`: CIDRs trusted for `X-Forwarded-*`, or `none`. Set it to the ingress controller's pod range. |
| `cors.allowedOrigins` | `https://claude.ai` | `MCP_CORS_ALLOWED_ORIGINS`. |
| `mcp.httpStateless` | `""` (`auto`) | `MCP_HTTP_STATELESS`: `"1"` stateless, `"0"` sessions (needs affinity). |
| `halopsa.url`, `clientId`, `authBaseUrl`, `publicBaseUrl`, `timezone` | | `HALOPSA_URL`, `HALOPSA_CLIENT_ID`, `AUTH_BASE_URL`, `HALOPSA_PUBLIC_URL`, `HALOPSA_TIMEZONE`. |
| `halopsa.clientSecret` | `""` | Stored in the chart's Secret. |
| `halopsa.cache.mode` | `memory` | HaloPSA read cache: `off`, `memory` (per pod) or `redis` (shared). See [Caching](../README.md#caching). |
| `halopsa.cache.tiers` | `reference` | Cached tiers, comma-separated: `reference`, `entity`, `list`, `sql`. |
| `halopsa.cache.ttlSeconds.*` | `900` / `60` / `30` / `60` | TTL per tier (`reference`, `entity`, `list`, `sql`). `0` turns a tier off. |
| `halopsa.cache.maxEntryBytes` | `1048576` | Responses larger than this aren't cached. |
| `halopsa.cache.memoryLimitMb` | `64` | Size limit of the in-process cache per pod. |
| `halopsa.cache.webhookTtlSeconds` | `900` | TTL for webhook-covered reads in `redis` mode when the webhook is enabled. `0` stops caching them beyond `tiers`. |
| `halopsa.webhook.secret`, `halopsa.webhook.username` | `""` | The [webhook receiver](../README.md#webhook-receiver)'s Basic-auth secret (stored in the chart's Secret) and username. |
| `halopsa.events.retentionHours`, `max`, `claimTimeoutMinutes` | `168` / `10000` / `30` | [Event inbox](../README.md#event-inbox) retention, size cap, and claim timeout. |
| `halopsa.workflow.enabled` | `false` | Runs the [workflow worker](../README.md#workflow-worker) (`HALOPSA_WORKFLOW_ENABLED=true`). Needs `webhook.secret`, a model API key, worker client credentials, `noteOutcomeId`, and `rules`. |
| `halopsa.workflow.provider`, `baseUrl`, `apiVersion` | `""` | Provider (`anthropic`, `openai`, `azure-openai`, `github-models`, `gemini`, `openai-compatible`) and optional endpoint overrides. |
| `halopsa.workflow.apiKey` / `anthropicApiKey` / `clientSecret` | `""` | Stored in the chart's Secret. Or use `halopsa.workflow.existingSecret` with keys `workflow_api_key` (or `anthropic_api_key`, overridable via `apiKeySecretKey`) and `halopsa_workflow_client_secret`. |
| `halopsa.workflow.clientId`, `noteOutcomeId` | `""` | The worker's HaloPSA API application and private-note outcome. |
| `halopsa.workflow.rules` / `existingRulesConfigMap` | `""` | Rules JSON rendered to a ConfigMap at `/app/workflow/rules.json`, or an existing ConfigMap (`rules.json`). |
| `halopsa.workflow.model`, `effort`, `approvers`, `approvalApplications`, `agentId`, `proposalTtlHours`, `maxRunsPerDay`, `concurrency`, `runTokenBudget`, `runTimeoutSeconds` | see `values.yaml` | Map to the `HALOPSA_WORKFLOW_*` settings. |
| `halopsa.proposals.enabled`, `clientId`, `clientSecret`, `existingSecret`, `noteOutcomeId`, `approvers`, `approvalApplications`, `agentId`, `proposalTtlHours` | `false` | Standalone human-in-the-loop proposal engine (`HALOPSA_PROPOSALS_ENABLED=true`). |
| `halopsa.triggers.enabled`, `config`, `existingConfigMap`, `timeoutSeconds`, `maxRetries` | `false` | Event, 5-field cron, and `on_demand` CloudEvents trigger router (`/app/triggers/triggers.json`). |
| `halopsa.clientCredentials.enabled`, `serviceClientId`, `serviceClientSecret`, `haloClientId`, `haloClientSecret`, `haloScopes`, `existingSecret` | `false` | Headless OAuth 2.1 `client_credentials` on `/token` for external runners. |
| `halopsa.postgres.connection`, `existingSecret`, `existingSecretKey` | `""` | PostgreSQL connection string for Ticket Playbooks (`halopsa_postgres_connection` key by default). |
| `halopsa.playbooks.enabled`, `minCount`, `noteOutcomeId`, `maxRunsPerDay`, `concurrency`, `model`, `config`, `existingConfigMap` | `false` | **Ticket Playbooks** (`HALOPSA_PLAYBOOKS_ENABLED=true`), optional custom kinds ConfigMap at `/app/playbooks/playbooks.json`. |
| `halopsa.dpKeyDir` | `/app/data/dp-keys` | DataProtection keys directory. |
| `halopsa.dataProtection.secret.existingSecret`, `existingSecretKey` | `""`, `dpkey_secret` | Existing Secret holding the key-ring secret (at least 32 characters), mounted as a file and passed as `HALOPSA_DPKEY_SECRET_FILE`. This or `certificate.existingSecret` is required: the chart fails to render without one. |
| `halopsa.dataProtection.certificate.existingSecret`, `certKey`, `passwordKey` | `""`, `dpkey.pfx`, `""` | Existing Secret holding a PFX that encrypts the key ring instead (`HALOPSA_DPKEY_CERT_FILE`), and optionally its password (`HALOPSA_DPKEY_CERT_PASSWORD_FILE`). Takes precedence over the secret. |
| `halopsa.dataProtection.unencrypted` | `false` | `HALOPSA_DPKEY_UNENCRYPTED=1`: run with the key ring unencrypted. Testing only. |
| `logFormat` | `json` | Use `text` only for debugging. |
| `readyVerbose` | `false` | Set `true` for trusted in-cluster scrapers only. |
| `halopsa.toolsets`, `halopsa.enabledTools` | `""` | `MCP_TOOLSETS` and `MCP_ENABLED_TOOLS`. Empty keeps the server's defaults. |
| `halopsa.readOnly` | `""` | `HALOPSA_READ_ONLY`. |
| `halopsa.api.maxTier`, `allowAdmin`, `allowDelete`, `allow`, `deny` | `""` | `HALOPSA_API_MAX_TIER`, `HALOPSA_API_ALLOW_ADMIN`, `HALOPSA_API_ALLOW_DELETE`, `HALOPSA_API_ALLOW`, `HALOPSA_API_DENY`. |
| `halopsa.requireHumanConfirmation` | `""` | `HALOPSA_REQUIRE_HUMAN_CONFIRMATION`. |
| `mcp.toolTimeoutSeconds` | `""` | `MCP_TOOL_TIMEOUT_SECONDS`. |
| `extraEnv`, `extraEnvFrom` | `[]` | Extra container env vars or `configMapRef`/`secretRef` sources rendered verbatim. |
| `persistence.enabled` | `true` | RWO PVC for tokens, DataProtection keys and the cached API catalog. |

Each value is rendered only when set, so an empty value keeps the server's default. Any other setting in the [Configuration reference](#configuration-reference) goes in `extraEnv` or `extraEnvFrom`, for example:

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

---

## Configuration reference

Every setting is an environment variable (a `.env` file in the working directory or a parent is read too; copy `.env.example`). Settings marked *(secret)* also accept `<NAME>_FILE`, the path of a file holding the value, which is the safer choice in containers. Out-of-range or invalid values for toolsets, write policy, cache, inbox, workflow, triggers, playbooks, channel, and tool timeout settings stop the server at startup with the reason.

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
| `MCP_ALLOW_HTTP_URLS` | _(unset)_ | `1` lets HTTP mode start when `HALOPSA_URL`, `AUTH_BASE_URL` or `HALOPSA_PUBLIC_URL` is `http://` to a host other than localhost (cleartext sign-ins and tokens). Local testing only |
| `HTTP_BIND_ALL` | _(unset)_ | `1` binds the desktop stdio sign-in listener (and the channel's sign-in redirect) to every interface instead of localhost. The stdio listener still answers only requests addressed to `localhost`, `127.0.0.1`, `[::1]` or the `AUTH_BASE_URL` host (any port) and returns `421 Misdirected Request` to others, so DNS rebinding can't reach it |
| `HALOPSA_AUTO_OPEN_LOGIN` | `1` | Desktop stdio and channel: open the sign-in page in a browser when not signed in. `0` disables |
| `TRUSTED_PROXY_CIDRS` | `127.0.0.0/8,::1/128` | Comma-separated CIDRs trusted for `X-Forwarded-*`; `none` disables. Behind an ingress or reverse proxy that isn't on localhost, set it to the proxy's range (in Kubernetes, the ingress controller's pod CIDR), or every request appears to come from the proxy |
| `LOG_FORMAT` | `text` (`json` in the Docker image) | `json` for structured logs, `text` for human-readable console output |
| **Sessions and token storage** | | |
| `HALOPSA_TOKEN_STORE_BACKEND` | `file` | `file`, or `redis` for multi-replica HTTP |
| `HALOPSA_TOKEN_STORE` | `./data/tokens.json` | Encrypted token store path (file backend). The built API catalog is cached in an `api-catalog` folder beside it when there's no Redis |
| `HALOPSA_REDIS_CONNECTION` | _(unset)_ | *(secret)* StackExchange.Redis connection string, used when the token store backend or `HALOPSA_CACHE` is `redis`; with it, the event inbox, workflow proposals, confirmation tokens and API catalog are shared through Redis too |
| `HALOPSA_DPKEY_DIR` | `./data/dp-keys` | DataProtection key ring. Replicas must share it |
| `HALOPSA_DPKEY_SECRET` | _(unset)_ | *(secret)* Encrypts the key ring at rest (AES-256-GCM); at least 32 characters, e.g. `openssl rand -hex 32`. HTTP mode refuses to start without this or `HALOPSA_DPKEY_CERT_FILE`; desktop stdio uses DPAPI on Windows and otherwise runs unencrypted with a warning. Keep it outside the data volume and never change it once users have signed in. See [Key ring encryption](#key-ring-encryption) |
| `HALOPSA_DPKEY_CERT_FILE` | _(unset)_ | PFX certificate that encrypts the key ring at rest. Takes precedence over `HALOPSA_DPKEY_SECRET` |
| `HALOPSA_DPKEY_CERT_PASSWORD` | _(unset)_ | *(secret)* Password of that certificate |
| `HALOPSA_DPKEY_UNENCRYPTED` | _(unset)_ | `1` lets HTTP mode start with the key ring unencrypted. Local testing only |
| `MCP_ACCESS_TOKEN_TTL_SECONDS` | `3600` | Lifetime of an MCP bearer token (300-86400). Clients renew it with their refresh token |
| `MCP_SESSION_MAX_AGE_DAYS` | `30` | Absolute session lifetime from sign-in (1-365); after it, refresh fails and the user signs in again (desktop stdio included) |
| **MCP transport** | | |
| `MCP_HTTP_STATELESS` | `auto` | `1`, `0` or `auto`. Stateless serves every `POST /mcp` independently, with no `Mcp-Session-Id` affinity. `auto` turns it on when `HALOPSA_TOKEN_STORE_BACKEND=redis`. Needed for several replicas and for callers that don't stick to one pod (Claude.ai org connectors). 2026-07-28 clients are always served statelessly. See [MCP protocol and limits](MCP-SURFACE.md#mcp-protocol-and-limits) |
| `MCP_HTTP_IDLE_TIMEOUT_MINUTES` | SDK default | When not stateless: idle lifetime of an initialize-handshake session before it answers 404 |
| `MCP_TOOL_TIMEOUT_SECONDS` | `200` | Longest a tool call may run (1-230) before it's stopped with "HaloPSA didn't answer within N s" |
| `MCP_CORS_ALLOWED_ORIGINS` | `https://claude.ai` | Comma-separated browser origins allowed for MCP and OAuth CORS (needed for Claude.ai connectors) |
| **Client registration (DCR)** | | |
| `MCP_DCR_INITIAL_ACCESS_TOKEN` | _(unset)_ | *(secret)* When set, `/register` needs it as a bearer, unless `MCP_ALLOW_OPEN_DCR=1`. Advertised in the authorization server metadata |
| `MCP_ALLOW_OPEN_DCR` | _(unset)_ | `1` allows unauthenticated DCR (needed for Claude.ai org connectors). Rate-limited |
| `MCP_DCR_ALLOWED_REDIRECT_URIS` | _(unset)_ | Comma-separated redirect URI allowlist, enforced at `/register` and `/authorize` after normalization. `--http` refuses to start with open DCR unless this is set |
| `MCP_DCR_ALLOW_ANY_REDIRECT` | _(unset)_ | `1` allows open DCR with no allowlist. Local testing only |
| **Tools** | | |
| `MCP_TOOLSETS` | `core,api,tickets,crm,assets,time,kb,reporting` | Toolsets to offer; `events`, `workflow`, `triggers`, and `playbooks` join the defaults when their features run, `sales` and `billing` are opt-in; `default` adds the defaults and `all` every one (e.g. `default,billing`). See [Tools and toolsets](MCP-SURFACE.md#tools-and-toolsets) |
| `MCP_ENABLED_TOOLS` | _(every tool in the enabled toolsets)_ | Comma-separated allowlist within the enabled toolsets, e.g. `halopsa_query,halopsa_list_tickets,halopsa_list_agents`. A name that isn't a tool (including a removed one), or whose toolset isn't enabled, stops the server at startup |
| `HALOPSA_ATTACHMENT_HOSTS` | `*.haloservicedesk.com` | Hosts `halopsa_download_attachment` may fetch HaloPSA's download links from, besides the HaloPSA host: host names or `*.domain` patterns, HTTPS on the default port only. Set it when your instance stores files elsewhere |
| `HALOPSA_ATTACHMENT_MAX_BYTES` | `10485760` | Largest attachment `halopsa_download_attachment` fetches or `halopsa_upload_attachment` (and attachments on tickets and actions) sends |
| `HALOPSA_ATTACHMENT_INLINE_IMAGE_BYTES` | `1048576` | Largest image `halopsa_download_attachment` returns as an image; larger ones return name, type and size only. At most `HALOPSA_ATTACHMENT_MAX_BYTES` |
| `HALOPSA_ATTACHMENT_INLINE_BYTES` | `102400` | Largest non-text, non-image file it returns as an embedded resource; larger ones return name, type and size only. At most `HALOPSA_ATTACHMENT_MAX_BYTES` |
| **Raw API catalog and write policy** | | |
| `HALOPSA_API_CATALOG` | `on` | `off` stops the server fetching the OpenAPI spec and building the [API operation catalog](MCP-SURFACE.md#raw-api-catalog-and-the-write-policy); the raw API tools then refuse every call |
| `HALOPSA_SPEC_FILE` | _(unset)_ | Local copy of the HaloPSA OpenAPI spec, used instead of fetching it from the instance |
| `HALOPSA_READ_ONLY` | `false` | `true` refuses every write: the typed write tools, POST and DELETE through `halopsa_api_invoke`, and applying `halopsa_setup_cache_webhook` |
| `HALOPSA_API_MAX_TIER` | `write` | Highest risk tier the raw API tools run without confirmation: `read`, `read-sensitive`, `write`, `side-effect`, `admin` or `destructive` |
| `HALOPSA_API_ALLOW_ADMIN` | `false` | `true` lets `halopsa_api_invoke` run `admin` operations (with confirmation unless `HALOPSA_API_MAX_TIER` is `admin` or higher) |
| `HALOPSA_API_ALLOW_DELETE` | `false` | `true` lets `halopsa_api_invoke` run DELETEs (with confirmation unless `HALOPSA_API_MAX_TIER` is `destructive`) |
| `HALOPSA_API_ALLOW` | _(unset)_ | Comma-separated path globs (`/Tickets*`, `POST /Actions`); when set, only matching operations are reachable. A pattern whose first segment has no `*` also unblocks `blocked` operations it matches |
| `HALOPSA_API_DENY` | _(unset)_ | Comma-separated path globs refused outright; deny wins over allow |
| `HALOPSA_REQUIRE_HUMAN_CONFIRMATION` | `false` | `true` refuses writes that need confirmation (through `halopsa_api_invoke`, applying `halopsa_setup_cache_webhook`, `halopsa_workflow_proposal_approve`, sending with `halopsa_trigger_fire`, and turning on a playbook's automation with `halopsa_playbook_upsert`) when the MCP client can't ask the user, and withholds the confirmation token. Clients that can ask (form elicitation) always do, whatever `confirm` the model sends |
| **Read cache** | | |
| `HALOPSA_CACHE` | `memory` | `off` (every read goes to HaloPSA), `memory` (in process) or `redis` (in process plus Redis, shared by replicas). See [Caching](../README.md#caching) |
| `HALOPSA_CACHE_TIERS` | `reference` | Cached tiers, comma-separated: `reference`, `entity`, `list`, `sql` (or `none`) |
| `HALOPSA_CACHE_REFERENCE_TTL_SECONDS` | `900` | TTL for reference data. Likewise `HALOPSA_CACHE_ENTITY_TTL_SECONDS` (`60`), `HALOPSA_CACHE_LIST_TTL_SECONDS` (`30`) and `HALOPSA_CACHE_SQL_TTL_SECONDS` (`60`). `0` turns the tier off |
| `HALOPSA_CACHE_MAX_ENTRY_BYTES` | `1048576` | Responses larger than this aren't cached |
| `HALOPSA_CACHE_MEMORY_LIMIT_MB` | `64` | Size limit of the in-process cache |
| `HALOPSA_CACHE_WEBHOOK_TTL_SECONDS` | `900` | TTL for webhook-covered reads in `redis` mode when `HALOPSA_WEBHOOK_SECRET` is set (memory mode keeps tier TTLs). `0` stops caching covered reads beyond `HALOPSA_CACHE_TIERS` |
| **Webhook receiver and event inbox** | | |
| `HALOPSA_WEBHOOK_SECRET` | _(unset)_ | *(secret)* Turns on `POST /webhooks/halopsa` (HTTP mode) and is its Basic-auth password. See [Webhook receiver](../README.md#webhook-receiver) |
| `HALOPSA_WEBHOOK_USERNAME` | `halopsa-mcp` | Basic-auth username for the webhook |
| `HALOPSA_EVENTS_RETENTION_HOURS` | `168` | How long the [event inbox](../README.md#event-inbox) keeps events (1-8784) |
| `HALOPSA_EVENTS_MAX` | `10000` | Most events the inbox keeps per tenant (1-1000000); the oldest are trimmed first |
| `HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES` | `30` | How long a claim on an event lasts before the event is new again (1-10080) |
| **Workflow worker** | | |
| `HALOPSA_WORKFLOW_ENABLED` | `false` | `true` turns the [workflow worker](../README.md#workflow-worker) on (HTTP mode only); its other settings are then required |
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
| `HALOPSA_WORKFLOW_APPROVAL_APPLICATIONS` | `nethelpdesk-agent-web-application` | Comma-separated HaloPSA applications (an action's `actionby_application_id`) whose `approve` notes count as a person's. Approval notes written through any other API application, including this server's own (so a model can't approve by adding a note), are ignored with a Warning. Notes without the field still count. Add your mobile app or another person-facing client here if agents approve from it |
| `HALOPSA_WORKFLOW_AGENT_ID` | _(from `/Agent/me`)_ | The service agent's id, if `/Agent/me` doesn't return it. Without either, note approvals are refused |
| `HALOPSA_WORKFLOW_PROPOSAL_TTL_HOURS` | `72` | How long a proposal can be approved (1-720) |
| `HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY` | `100` | Model runs per UTC day, per tenant, across replicas (1-100000) |
| `HALOPSA_WORKFLOW_CONCURRENCY` | `2` | Events processed at once per replica (1-16) |
| `HALOPSA_WORKFLOW_RUN_TOKEN_BUDGET` | `150000` | Input plus output tokens one run may use across its model calls (10000-2000000); rules can override it |
| `HALOPSA_WORKFLOW_RUN_TIMEOUT_SECONDS` | `120` | Wall-clock limit for one run (10-900); rules can override it |
| `HALOPSA_WORKFLOW_POLL_SECONDS` | `10` | How often the inbox is polled (1-300) |
| **Open Backbone (standalone proposals, triggers & headless auth)** | | See [INTEROP-SPEC.md](INTEROP-SPEC.md) |
| `HALOPSA_PROPOSALS_ENABLED` | `false` | `true` enables the standalone proposal engine and `halopsa_workflow_proposal_create` without an LLM API key or rules file |
| `HALOPSA_TRIGGERS_FILE` | _(unset)_ | Path to the JSON trigger config (`{"triggers": [...]}`; see [triggers.example.json](triggers.example.json)) for signed CloudEvents 1.0 event, 5-field cron, and `on_demand` webhooks |
| `HALOPSA_TRIGGERS_TIMEOUT_SECONDS` | `15` | Per-attempt timeout for outbound trigger webhooks (1-120) |
| `HALOPSA_TRIGGERS_MAX_RETRIES` | `3` | Retry count on 408/429/5xx/network trigger delivery errors (0-5) |
| `MCP_CLIENT_CREDENTIALS_ENABLED` | `false` | `true` enables OAuth 2.1 `grant_type=client_credentials` on `/token` (`client_secret_basic` and `client_secret_post`) |
| `MCP_SERVICE_CLIENT_ID` | _(required with client_credentials)_ | Client ID presented by headless external runners at `/token` |
| `MCP_SERVICE_CLIENT_SECRET` | _(required with client_credentials)_ | *(secret)* Client secret presented by headless external runners at `/token` |
| `HALOPSA_SERVICE_CLIENT_ID` | _(falls back to `HALOPSA_WORKFLOW_CLIENT_ID`)_ | HaloPSA API-only app client ID used server-side for `client_credentials` and trigger ticket conditions |
| `HALOPSA_SERVICE_CLIENT_SECRET` | _(falls back to `HALOPSA_WORKFLOW_CLIENT_SECRET`)_ | *(secret)* HaloPSA API-only app client secret |
| `HALOPSA_SERVICE_SCOPES` | `read:tickets edit:tickets read:customers read:assets read:knowledge` | Space-separated HaloPSA scopes requested for `client_credentials` sessions |
| **Ticket Playbooks (PostgreSQL + AI)** | | See [playbooks.example.json](playbooks.example.json) |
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
| `MCP_METRICS_ENABLED` | `0` | `1` serves `/metrics` (Prometheus text format), gated by `MCP_METRICS_TOKEN`. See [Metrics](../README.md#metrics) |
| `MCP_METRICS_TOKEN` | _(unset)_ | Bearer token required for `/metrics`; without it `/metrics` isn't served |
| `MCP_READY_VERBOSE` | `0` | `1` adds detailed checks to `/ready`, for trusted scrapers |

---

## Troubleshooting

**"NOT AUTHENTICATED"**
1. Desktop stdio: call `halopsa_setup` or open `http://localhost:3000/` and use the login URL in your browser. If port 3000 is in use, the log names the fallback port and its login URL.
2. After signing in, retry in your MCP client; no restart is needed.
3. Remote HTTP clients: reconnect the integration or start a new session. Sessions end after `MCP_SESSION_MAX_AGE_DAYS`.

**The server stops at startup**
The log names the setting. Common causes after an upgrade: `MCP_ENABLED_TOOLS` names a removed tool or one whose toolset isn't in `MCP_TOOLSETS`; `HALOPSA_WORKFLOW_ENABLED=true` or `HALOPSA_PLAYBOOKS_ENABLED=true` is missing a required credential/connection string; an out-of-range number; HTTP mode with open client registration and no `MCP_DCR_ALLOWED_REDIRECT_URIS`; or HTTP mode with no `HALOPSA_DPKEY_SECRET` or `HALOPSA_DPKEY_CERT_FILE` (see [Key ring encryption](#key-ring-encryption)). See the [migration guide](MIGRATION-2.0.md).

**"Tool '…' is not enabled on this deployment"**
The tool's toolset isn't enabled or `MCP_ENABLED_TOOLS` leaves it out. See [Tools and toolsets](MCP-SURFACE.md#tools-and-toolsets).

**"HaloPSA didn't answer within N s"**
HaloPSA was too slow for one request (60 s) or the whole call (`MCP_TOOL_TIMEOUT_SECONDS`). Ask for a smaller page, a narrower filter or a smaller `TOP N`.

**A result says `truncated`**
It would have been over 150,000 characters. Ask for fewer rows or fields; lists keep their first records, and the JSON before the note is complete and valid.

**A status change reports `status.applied=false`**
HaloPSA's ticket workflow didn't allow that status from the current step. Use the outcome the workflow expects for that change; see [Write semantics](MCP-SURFACE.md#write-semantics).

**SQL errors**
`halopsa_query` returns HaloPSA's reason for rejected SQL, with a column suggestion when a name is wrong. Column names are database names (call `halopsa_get_schema` or `halopsa_db_catalog`), `ORDER BY` needs `TOP N`, and datetimes are UTC. For satisfaction surveys use the `feedback` table.

**The raw API tools refuse every call**
The operation catalog isn't loaded. With `MCP_READY_VERBOSE=1`, `/ready` shows `checks.api_catalog` and why; `HALOPSA_SPEC_FILE` can supply the spec when the instance's can't be fetched.

**A cached result is stale**
Call `halopsa_clear_cache`, or set up the [webhook receiver](../README.md#webhook-receiver) so HaloPSA changes evict the cache.

**Timesheet record not found**
1. Look up the timesheet ID with `halopsa_query`: `SELECT TSid, TSunum, TSdate FROM timesheet WHERE TSunum = <agent_id> AND TSdate >= '2026-03-04T00:00:00Z'`
2. If no record exists for the date, call `halopsa_create_timesheet` before updating it.

**Multiple replicas lose sessions or proposals**
Configure `HALOPSA_TOKEN_STORE_BACKEND=redis` and `HALOPSA_REDIS_CONNECTION` (or `HALOPSA_REDIS_CONNECTION_FILE`), and ensure all replicas share `HALOPSA_DPKEY_DIR`.
