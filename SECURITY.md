# Security Policy

## Supported versions

Security fixes are applied to the latest release on the `master` branch and published as a new container image tag (`ghcr.io/sumerian-software/halopsa-mcp`).

| Version | Supported |
| ------- | --------- |
| Latest release | Yes |
| Older releases | Best effort — upgrade recommended |

## Reporting a vulnerability

**Please do not open a public GitHub issue for security vulnerabilities.**

Report security issues privately via [GitHub Security Advisories](https://github.com/Sumerian-Software/halopsa-mcp/security/advisories/new) on this repository.

If you cannot use that form, email the maintainers through the contact method on the [Sumerian Software](https://github.com/Sumerian-Software) GitHub organization.

Include as much detail as possible:

- Description of the issue and potential impact
- Steps to reproduce
- Affected deployment mode (stdio, Docker, Kubernetes)
- Any suggested fix or mitigation

We aim to acknowledge reports within **3 business days** and will coordinate disclosure once a fix is available.

## Security-sensitive areas

When reviewing or reporting issues, pay particular attention to:

- OAuth / PKCE flow and token storage (`Modules/Authentication/`)
- Dynamic Client Registration (`/register`) and `MCP_DCR_INITIAL_ACCESS_TOKEN`
- SQL forwarding (`SqlGuard`, `halopsa_query`)
- Multi-tenant session isolation in HTTP mode
- Container and Helm hardening defaults

## Safe deployment reminders

- **HTTP mode (`--http`) refuses to start with open client registration and no redirect allowlist.** Gate `/register` with `MCP_DCR_INITIAL_ACCESS_TOKEN`, or restrict it with `MCP_DCR_ALLOWED_REDIRECT_URIS` (enforced at `/register` and `/authorize`, so tightening it also cuts off clients registered earlier). `MCP_DCR_ALLOW_ANY_REDIRECT=1` skips the check, for local testing only
- Set `HALOPSA_DPKEY_SECRET` (or `HALOPSA_DPKEY_CERT_FILE`) so the DataProtection key ring is encrypted at rest; HTTP mode refuses to start without one. Keep the secret apart from the data volume and its backups, and the key directory off volumes others can read
- Desktop stdio binds OAuth to **127.0.0.1** by default; set `HTTP_BIND_ALL=1` only if you understand the LAN exposure risk
- Set `TRUSTED_PROXY_CIDRS` behind ingress (defaults to loopback only); use `none` to disable forwarded headers
- Use `halopsa.tokenStore.backend=redis` when `replicaCount > 1`; keep Redis on a private network with TLS; store Redis credentials in Kubernetes Secrets
- Helm chart enables **NetworkPolicy** by default; provide `dcrInitialAccessToken` via chart Secret or `existingSecret`
- Pin Docker images to a SemVer tag or digest, not `latest`
- Rotate DataProtection keys and token stores according to your org policy
- HaloPSA upstream error bodies and full SQL are **not** written to Information-level logs or returned to clients
- Redis session payloads are **encrypted with DataProtection** before write (same key ring as file backend)
- Redis keys and values hold only **SHA-256 hashes** of MCP bearer and refresh tokens, never the tokens; OAuth flow entries in Redis are encrypted too
- MCP bearer tokens **expire** after `MCP_ACCESS_TOKEN_TTL_SECONDS` (default 1 hour) and sessions after `MCP_SESSION_MAX_AGE_DAYS` (default 30); refresh rotates both tokens, and replaying a rotated refresh token revokes the session
- The raw API tools reach only operations in the instance's API catalog, under relative `/api/` paths, with GETs (`halopsa_api_get`) and POST/DELETE (`halopsa_api_invoke`) in separate tools. Side-effect, admin and destructive writes need a single-use, session-bound confirmation token; admin and DELETE are off unless enabled; `/Application`, credential and impersonation endpoints are blocked. `HALOPSA_READ_ONLY=true` allows only GETs
- NuGet dependencies are **lockfile-pinned** (`packages.lock.json`); CI restores with `--locked-mode`
- PR CI runs **Trivy** on a built Docker image; releases no longer publish a `latest` tag
- GitHub Actions are **pinned to commit SHAs**; Dependabot bumps the `# vN` comment
- Helm supports **`image.digest`** (`repository@sha256:...`) for immutable AKS deploys
- Desktop stdio creates `logs/` with **0700** permissions
