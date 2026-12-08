# Contributing to HaloPSA MCP Server

Thanks for your interest in contributing. This project bridges [HaloPSA](https://halopsa.com/) to the [Model Context Protocol](https://modelcontextprotocol.io/) so MCP clients can query and manage PSA data safely.

Please read our [Code of Conduct](CODE_OF_CONDUCT.md) before participating.

## Getting started

### Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- A HaloPSA tenant with an OAuth API application (see [README.md](README.md#halopsa-setup))

### Local setup

```bash
git clone https://github.com/redanthrax/halopsa-mcp.git
cd halopsa-mcp
cp .env.example .env   # fill in HALOPSA_URL and HALOPSA_CLIENT_ID
dotnet build
dotnet test
```

Stdio mode (desktop MCP client):

```bash
dotnet run
```

HTTP mode (production-like):

```bash
dotnet run -- --http
```

### Testing changes against a real HaloPSA tenant

`scripts/local-mcp.sh` builds the working tree in Docker (no local .NET SDK needed) and runs it as a stdio MCP server, with the OAuth listener on `127.0.0.1:${HTTP_PORT:-3000}` and tokens in the `halopsa-mcp-local-data` volume.

1. Put `HALOPSA_URL`, `HALOPSA_CLIENT_ID` and, if 3000 is taken, `HTTP_PORT` in `.env`. The HaloPSA API application must list `http://localhost:<port>/callback` as a login redirect URL.
2. Register it with your MCP client. For Claude Code, a project `.mcp.json` (gitignored):
   ```json
   { "mcpServers": { "halopsa-local": { "type": "stdio", "command": "scripts/local-mcp.sh" } } }
   ```
3. Connect, call `halopsa_setup` and open the `login_url` it returns. The session survives restarts.
4. After a code change, reconnect the server: it rebuilds first. A cold rebuild can outlast the client's startup timeout (`MCP_TIMEOUT` in Claude Code), so build once with `docker build -t halopsa-mcp:local-dev .` before reconnecting.

Set `HALOPSA_LOG_UPSTREAM_ERRORS=1` in `.env` to see HaloPSA's reason for rejected requests in the server's stderr log.

## Project layout

| Path | Purpose |
| ---- | ------- |
| `Modules/Authentication/` | OAuth 2.1, PKCE, DCR, encrypted token storage |
| `Modules/HaloPsa/` | API client, handlers, queries (`Queries/`) and commands (`Commands/`), SQL guard |
| `Modules/Mcp/` | MCP tools (`HaloPsaMcpTools.*.cs`, one file per area) |
| `Modules/Common/` | Shared config, middleware, request-path logging (`HotPathLog`) |
| `Modules/Hosting/` | HTTP and stdio host setup |
| `Internal/Generated/` | Pre-generated Wolverine handler code (regenerate with `scripts/wolverine-codegen.sh`) |
| `tests/HaloPsaMcp.Tests/` | Unit tests (xUnit) |
| `schema/` | Offline reporting DB catalog for schema discovery tools |
| `helm/halopsa-mcp/` | Kubernetes deployment chart |

Handlers live in `Modules/HaloPsa/Handlers/` and are invoked by Wolverine from MCP tools. Prefer adding business logic in handlers rather than in the tool layer.

Wolverine runs in `TypeLoadMode.Static`: the handler code it dispatches through is pre-generated into `Internal/Generated/`. After adding, removing or changing a handler (including its parameters or the services it takes), regenerate and commit the result:

```bash
scripts/wolverine-codegen.sh
```

The app fails at startup with `MissingPreBuiltTypesException` if a handler has no generated code, and CI fails if `Internal/Generated/` is stale.

## Making changes

1. **Fork** the repository and create a branch from `master`.
2. **Keep scope focused** — one logical change per pull request.
3. **Match existing style** — nullable enabled, file-scoped namespaces where used, minimal comments.
   Warnings fail the build. Fix them rather than suppressing; if a rule truly doesn't fit, scope the suppression as narrowly as possible and give the reason.
4. **Add tests** for security-sensitive or non-trivial logic (`SqlGuard`, auth, SQL builders, handlers).
5. **Update README.md** when adding tools, env vars, or deployment changes.
   Add a line under `## [Unreleased]` in `CHANGELOG.md` for anything a user or operator would notice.
6. **Run the test suite** before opening a PR:

   ```bash
   dotnet test tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj --configuration Release
   ```

   The Redis token-store tests skip unless `HALOPSA_TEST_REDIS` points at a Redis they may flush (database 15). CI runs them against a Redis service container:

   ```bash
   docker run -d --rm -p 6379:6379 redis:7-alpine
   HALOPSA_TEST_REDIS=localhost:6379,allowAdmin=true,defaultDatabase=15 dotnet test tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj
   ```

## Pull requests

- Describe the problem and your approach.
- Note any HaloPSA API quirks you discovered.
- Include a test plan (commands run, manual steps if applicable).
- Do not commit secrets (`.env`, tokens, client secrets).

CI runs build, tests, and a vulnerable NuGet package scan on every PR.

## Security

See [SECURITY.md](SECURITY.md) for vulnerability reporting. Do not open public issues for security bugs.

## Questions

Open a [GitHub Discussion](https://github.com/redanthrax/halopsa-mcp/discussions) or issue for questions that are not security-sensitive.

## Releases

1. In a PR, move the `## [Unreleased]` entries in `CHANGELOG.md` under a new `## [x.y.z] - YYYY-MM-DD` heading, and set `version` and `appVersion` in `helm/halopsa-mcp/Chart.yaml` to `x.y.z`. CI fails if these three disagree.
2. After merge, tag master: `git tag -a vx.y.z -m "..." && git push origin vx.y.z`.
3. Approve the `release` environment deployment. The workflow checks the tag against the CHANGELOG and chart, publishes the signed image, and creates the GitHub release from the CHANGELOG section.
