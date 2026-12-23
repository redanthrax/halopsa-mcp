# Contributing to HaloPSA MCP Server

Thanks for your interest in contributing. This project bridges [HaloPSA](https://halopsa.com/) to the [Model Context Protocol](https://modelcontextprotocol.io/) so MCP clients can query and manage PSA data safely.

Please read our [Code of Conduct](CODE_OF_CONDUCT.md) before participating.

## Getting started

### Prerequisites

- The [.NET 11 SDK](https://dotnet.microsoft.com/download), or Docker (every command below has a Docker form)
- For testing against a real tenant: a HaloPSA instance with an API application (see the README's [Quick start](README.md#1-create-a-halopsa-api-application)). Use a test client in HaloPSA for anything that writes

### Build and test

```bash
git clone https://github.com/Sumerian-Software/halopsa-mcp.git
cd halopsa-mcp
dotnet user-secrets set HALOPSA_URL https://yourcompany.halopsa.com
dotnet user-secrets set HALOPSA_CLIENT_ID your-client-id
dotnet restore HaloPsaMcp.csproj --locked-mode
dotnet restore tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj
dotnet build HaloPsaMcp.csproj -c Release --no-restore
dotnet test tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj -c Release
```

Without a local .NET 11 SDK, run the same steps in the SDK image (the Dockerfile pins the same version):

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:11.0.100 sh -c '
  dotnet restore HaloPsaMcp.csproj --locked-mode &&
  dotnet restore tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj &&
  dotnet build HaloPsaMcp.csproj -c Release --no-restore &&
  dotnet test tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj -c Release'
```

Add `-v ~/.nuget/packages:/root/.nuget/packages` to reuse your package cache between runs. The main project restores in locked mode from `packages.lock.json`; the test project has no lock file on purpose.

To build the container image: `docker build -t halopsa-mcp:local-dev .`

### Running it

- Stdio mode (desktop MCP client): `dotnet run`
- HTTP mode (production-like): `dotnet run -- --http`. It refuses to start with open client registration unless `MCP_DCR_INITIAL_ACCESS_TOKEN` or `MCP_DCR_ALLOWED_REDIRECT_URIS` is set
- Claude Code channel: `dotnet run -- --channel` with `HALOPSA_CHANNEL_SERVER_URL` set, or `scripts/local-channel.sh`

### Testing changes against a real HaloPSA tenant

`scripts/local-mcp.sh` builds the working tree in Docker (no local .NET SDK needed) and runs it as a stdio MCP server, with the OAuth listener on `127.0.0.1:${HTTP_PORT:-3000}` and tokens in the `halopsa-mcp-local-data` volume.

1. Put `HALOPSA_URL`, `HALOPSA_CLIENT_ID` and, if 3000 is taken, `HTTP_PORT` with `dotnet user-secrets set`, or as environment variables if you have no .NET SDK. The HaloPSA API application must list `http://localhost:<port>/callback` as a login redirect URL.
2. Register it with your MCP client. For Claude Code, a project `.mcp.json` (gitignored):
   ```json
   { "mcpServers": { "halopsa-local": { "type": "stdio", "command": "scripts/local-mcp.sh" } } }
   ```
3. Connect, call `halopsa_setup` and open the `login_url` it returns. The session survives restarts.
4. After a code change, reconnect the server: it rebuilds first. A cold rebuild can outlast the client's startup timeout (`MCP_TIMEOUT` in Claude Code), so build once with `docker build -t halopsa-mcp:local-dev .` before reconnecting.

Set `HALOPSA_LOG_UPSTREAM_ERRORS` to `1` the same way to see HaloPSA's reason for rejected requests in the server's stderr log.

## Project layout

| Path | Purpose |
| ---- | ------- |
| `Program.cs` | Picks the host mode (`--http`, `--channel`, otherwise desktop stdio) |
| `Modules/` | One folder per module. Each has an `IModuleRegistrar` (`Modules/IModuleRegistrar.cs`) that registers its services; `Modules/Modules.cs` runs them in `Priority` order |
| `Modules/Authentication/` | OAuth 2.1 authorization server, PKCE, DCR, encrypted token storage (file or Redis) |
| `Modules/HaloPsa/` | HaloPSA client (`Services/`), Wolverine handlers (`Handlers/`) with their queries (`Queries/`) and commands (`Commands/`), the read cache (`Caching/`), the API operation catalog and its overlay (`Catalog/`), raw API tools and the write policy (`RawApi/`), typed-tool helpers (`Typed/`), the webhook receiver (`Endpoints/`) and the event inbox (`Events/`) |
| `Modules/Mcp/` | MCP tools (`HaloPsaMcpTools.*.cs`, one file per area), the toolset registry (`McpToolsets.cs`), the tool filter pipeline with audit, read-only, time and size limits (`McpServerSetup.cs`, `McpToolLimits.cs`), session instructions and HTTP transport options |
| `Modules/Channel/` | Claude Code channel (`--channel`) |
| `Modules/Common/` | Shared config, security helpers (`SecretEnv`, startup guards, CORS), middleware, metrics, request-path logging (`HotPathLog`), and the shell, stylesheet and fonts every HTML page uses (`Pages/`) |
| `Modules/Hosting/` | HTTP and stdio host setup |
| `Internal/Generated/` | Pre-generated Wolverine handler code |
| `tests/HaloPsaMcp.Tests/` | xUnit tests; `TestDoubles/` has HTTP stubs and a manual clock |
| `schema/` | Offline reporting database catalog and reference docs for the schema tools |
| `helm/halopsa-mcp/` | Kubernetes chart |
| `docs/` | Setup, usage, tool reference and migration guides |
| `scripts/` | `local-mcp.sh`, `local-channel.sh`, `user-secrets.sh`, `wolverine-codegen.sh` |

Typed tools call handlers in `Modules/HaloPsa/Handlers/` through Wolverine's `IMessageBus`. Prefer adding business logic in handlers rather than in the tool layer. A new tool must be added to a toolset in `McpToolsets.cs`, or the server refuses to start, and needs MCP annotations (`ReadOnly`, `Destructive`, `Idempotent`, `OpenWorld`) on its `[McpServerTool]` attribute. Tools that change HaloPSA are registered as writes so `HALOPSA_READ_ONLY` refuses them.

### Wolverine code generation

Wolverine runs in `TypeLoadMode.Static`: the handler code it dispatches through is pre-generated into `Internal/Generated/`. After adding, removing or changing a handler (including its parameters or the services it takes), regenerate and commit the result:

```bash
scripts/wolverine-codegen.sh
```

The script needs a local .NET 11 SDK; in Docker, run it inside the SDK image as above (it uses `bash`). The app fails at startup with `MissingPreBuiltTypesException` if a handler has no generated code, and CI fails if `Internal/Generated/` is stale.

### Redis tests

Tests for the Redis token store, OAuth flow store, cache and event inbox skip unless `HALOPSA_TEST_REDIS` points at a Redis they may flush (database 15). CI runs them against a Redis service container:

```bash
docker run -d --rm -p 6379:6379 redis:7-alpine
HALOPSA_TEST_REDIS=localhost:6379,allowAdmin=true,defaultDatabase=15 dotnet test tests/HaloPsaMcp.Tests/HaloPsaMcp.Tests.csproj -c Release
```

Tests that change environment variables or other process-wide state belong to the `ProcessState` collection, which doesn't run in parallel.

## Making changes

1. **Fork** the repository and create a branch from `master`.
2. **Keep scope focused**: one logical change per pull request.
3. **Match existing style**: nullable enabled, file-scoped namespaces where used.
4. **Keep comments minimal.** Write one only when the code can't say it: a non-obvious reason, a constraint or workaround that would otherwise be "fixed" back into a bug, or a link to the external documentation a value comes from. Don't restate the code or describe the change; that belongs in the commit message. Keep XML doc comments short where the surrounding code has them.
5. **Zero warnings.** The build runs with `AnalysisMode=All` and `TreatWarningsAsErrors`. Fix warnings rather than suppressing them; if a rule truly doesn't fit, scope the suppression as narrowly as possible and give the reason.
6. **Keep CodeQL clean.** CodeQL runs the `security-and-quality` queries on every PR. Patterns it flags here: `foreach` loops that only filter or map (use LINQ), catch-all `catch (Exception)` outside true boundaries (catch specific exceptions, or filter with `when`), empty catch blocks, overly complex boolean expressions, float equality, `Path.Combine` (use `Path.Join`), and undisposed locals.
7. **Add tests** for security-sensitive or non-trivial logic (`SqlGuard`, auth, the write policy, SQL builders, handlers, anything a tool returns).
8. **Update the docs.** README.md for new tools, env vars or deployment changes (the tool tables list each tool's annotations, and every env var the code reads belongs in the configuration reference). Describe anything a user or operator would notice in the PR title and description: the release notes are generated from merged PRs.
9. **Keep tenant details out.** The repository is public: no company names, tenant URLs, client, site, ticket or agent ids from a real instance in code, tests, docs, commit messages or PR text. Use placeholders such as `https://yourcompany.halopsa.com` and `https://mcp.example.com`.
10. **Run the build and tests** (above) before opening a PR.

## Pull requests

- Describe the problem and your approach; fill in the PR template's test plan.
- Note any HaloPSA API quirks you discovered.
- Do not commit secrets (tokens, client secrets, `.env` files).
- Pull requests are merged by rebase, without merge commits, so each commit lands on `master` as written: keep commits self-contained with clear messages.

CI runs the build, tests (with Redis), a check that `Internal/Generated/` is current, a vulnerable NuGet package scan, a container smoke test and image scan, and CodeQL.

## Security

See [SECURITY.md](SECURITY.md) for vulnerability reporting. Do not open public issues for security bugs.

## Questions

Open a [GitHub Discussion](https://github.com/Sumerian-Software/halopsa-mcp/discussions) or issue for questions that are not security-sensitive.

## Releases

1. In a PR, set `version` and `appVersion` in `helm/halopsa-mcp/Chart.yaml` to `x.y.z`. CI fails if they disagree.
2. After merge, tag master: `git tag -a vx.y.z -m "..." && git push origin vx.y.z`.
3. Approve the `release` environment deployment. The workflow checks the tag against the chart, publishes the signed image, and creates the GitHub release with notes generated from the PRs merged since the previous tag.
