## Project Overview

Nocturne is a .NET 11 rewrite of the Nightscout diabetes management API with 1:1 API compatibility with the legacy JavaScript implementation. v1, v2, and v3 are all earmarked for keeping with the original API.

## Running the application

To run the application run the following command:

```
aspire run
```

If there is already an instance of the application running it will prompt to stop the existing instance. The `nocturne-api` resource runs under `dotnet watch`: method-body edits hot-reload, and a rude edit restarts only the API process. You only need to restart the application if code under `src/Aspire/` is changed, but if you experience problems it can be useful to reset everything to the starting state.

The Aspire dashboard is off by default (`Aspire__OptionalServices__AspireDashboard__Enabled=true aspire run` turns it on). Without it, use `aspire describe`, `aspire logs <resource>` and `aspire resource <resource> <command>` (e.g. `aspire resource nocturne-api restart`; the tenant commands such as seed-tenant live on `nocturne-postgres-server`). A stack with no tenants seeds a `dev` tenant with sample data on start (`https://dev.nocturne.localhost:1612`), and dev auto-login signs you in. Start with `Dev__AutoLogin=false` when testing auth itself, and add `Dev__AutoSeed__Enabled=false` to reach the first-run wizard.

## Development Commands

```bash
# Start with Aspire (orchestrates all services + PostgreSQL)
aspire run

# A new Linux machine: install the toolchain, the web packages, a browser and the first API build.
# The devcontainer and Claude Code cloud sessions run it at their start; a second run takes seconds.
# It holds no version, it reads each from the file that owns it.
scripts/setup.sh

# Build solution
dotnet build

# Run tests: only the ones near your change, always through the gate (see Testing)
scripts/test-gate.sh dotnet tests/Unit/Nocturne.API.Tests "FullyQualifiedName~EntryServiceTests"
scripts/test-gate.sh web-changed

# Every guard (rules over the repository's files), before every push; the opt-in hook runs it
scripts/test-gate.sh guards
git config core.hooksPath .githooks    # once per clone: pre-push runs the guards (--no-verify skips)

# End-to-end suite (CI only for agents): production images in docker compose, vitest API + Playwright web specs
cd e2e && pnpm install && pnpm e2e     # build changed images, up, run all, down
cd e2e && pnpm e2e:up                  # leave the stack up; prints URL, token, connection string
cd e2e && pnpm e2e:upgrade             # latest release -> this checkout on one database
cd e2e && pnpm e2e:overlap             # previous main build serving while this checkout migrates

# Type checking for frontend
cd src/Web/packages/app && pnpm run check

# Lint the frontend before pushing (CI gate: no errors, warnings capped in each package.json)
cd src/Web && pnpm --recursive --no-bail run lint:ci
```

Aspire orchestrates everything. The API build regenerates the NSwag client and all that is generated from it when the client is missing or older than the API's public surface (controllers, DTOs, attributes), `nswag.json` or `Directory.Packages.props` (which pins NSwag), and only the step concerned when the generator, config or version pin of a later step changed or a file it wrote is missing (`CLAUDE.md` lists them); `dotnet watch` rebuilds skip it. Force a regen with `dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true`.

## Architecture

Nocturne follows Clean Architecture. Frontend interfaces are also derived from the NSwag model (although due to NSwag peculiarities, models that need to be generated have to exist in an endpoint, which is what the metadata controller is for)

```
src/
├── API/Nocturne.API           # REST API (Nightscout-compatible endpoints)
├── Aspire/                    # .NET Aspire service orchestration
├── Connectors/                # Data source integrations (Dexcom, Glooko, Libre, etc.)
├── Core/
│   ├── Nocturne.Core.Clinical     # Clinical calculators (statistics, IOB/COB, sleep)
│   ├── Nocturne.Core.Contracts    # Interfaces used across projects
│   ├── Nocturne.Core.Models       # Domain models
│   ├── Nocturne.Core.Constants    # Shared constants (ServiceNames)
│   └── oref                       # Oref rust library
├── Infrastructure/            # Data access, caching, security
├── Services/                  # Background services
└── Web/                       # pnpm monorepo (SvelteKit app + WebSocket bridge)
    └── packages/
        ├── app/               # @nocturne/app - SvelteKit frontend
        ├── portal/            # @nocturne/portal - SvelteKit frontend for the portal
        └── bridge/            # @nocturne/bridge - SignalR to Socket.IO bridge

tests/
├── Unit/                      # Unit tests
├── Integration/               # Integration tests (use Testcontainers)
└── Performance/               # Performance benchmarks
```

## Key Patterns

### Layers and where an interface lives

The dependency rule: nothing in `Core` references `Infrastructure`, `Connectors` or the API, and neither
`Infrastructure` nor `Connectors` references the API. The API project is the host and also holds the application
layer: `src/API/Nocturne.API/Services/` is the use cases, and `Controllers/` translates HTTP to them. A controller
depends on services; a service never names a controller namespace (`ServicesDoNotNameControllersGuardTests`).

Where a service interface goes follows from who is on the other side of it:

- Anything outside the API implements or consumes it (Infrastructure, a connector, another host): it lives in
  `Core.Contracts`.
- Only host services and controllers use it: it lives beside its service in `Services/`.
- A contract whose types live in `Core.Clinical` cannot be in `Core.Contracts`, which does not reference it. It lives
  beside its service.

Caching follows the second case. `ICacheService` (`Infrastructure.Cache`) is the store, usable from any layer.
`ITenantCache` is the host's policy over it: every key names the tenant and the reader partition, so only readers who
see the same rows share a value. Only host code uses it; Infrastructure clears it through
`ILegacyReadCacheInvalidation` in `Core.Contracts`, which the host implements. What a cached value may contain is
stated on `ITenantCache`.

```csharp
// Interface: src/Core/Nocturne.Core.Contracts/Entries/IEntryService.cs
// Implementation: src/API/Nocturne.API/Services/Entries/EntryService.cs
builder.Services.AddScoped<IEntryService, EntryService>();
```

### Where a request or response type lives

- Used by one controller: in that controller's file.
- Used by a service or by a second controller: in `src/API/Nocturne.API/Models/`.
- `Core.Models` holds domain types only, not request or response shapes.

The rule applies to new code and to a type you are already moving. Do not move types only to satisfy it: a type's name
reaches the generated TypeScript client, and its namespace does not.

### Nightscout Endpoint Compatibility

Use `[NightscoutEndpoint]` attribute to document legacy endpoint mapping:

```csharp
[HttpGet("current")]
[NightscoutEndpoint("/api/v1/entries/current")]
public async Task<ActionResult<Entry[]>> GetCurrentEntry(...)
```

### Connector Pattern

Data connectors derive from `BaseConnectorService<TConfig>`, which implements `IConnectorService<TConfig>`:

- Implement `AuthenticateAsync()` and `PerformSyncInternalAsync()`
- Configuration via `IConnectorConfiguration` with `Validate()` method
- Reference: `src/Connectors/Nocturne.Connectors.Dexcom/`

### Timestamp Handling

Domain models use **mills-first** timestamps - Unix milliseconds is canonical:

```csharp
// Entry.Mills is the source of truth
// Entry.Date and Entry.DateString are computed properties
```

## Database

- **PostgreSQL** via Entity Framework Core
- Domain models (`Entry`) → Database entities (`EntryEntity`) via mappers in `Infrastructure.Data/Mappers/`
- EF migrations live in `Nocturne.Infrastructure.Data.Migrations` (loaded by the API at runtime, not referenced at compile time): `dotnet ef migrations add <Name> -p src/Infrastructure/Nocturne.Infrastructure.Data.Migrations -s src/API/Nocturne.API`. `dotnet watch` does not see that project, so restart the API afterwards: `aspire resource nocturne-api restart`. Declare each new migration `[OverlapSafe]` or `[NotOverlapSafe("reason")]` (`docs/postgres/overlap-safe-migrations.md`)
- Tables use snake_case: `entries`, `treatments`
- UUID v7 for new records, preserve `OriginalId` for MongoDB migration compatibility

## Testing

- **xUnit** + **FluentAssertions** + **Moq**
- Tests mirror source structure: `tests/Unit/Nocturne.{Project}.Tests/`
- Use `[Trait("Category", "Integration")]` for integration tests
- A test that reads the repository (source text, syntax trees, project files, routes) through
  `RepoTree` or a helper over it is a guard: it carries `[Trait("Category", "Guard")]` beside
  `Unit`, on the class or on each such method, and lives under `tests/Unit`. `GuardTraitTests`
  fails on one without it
- A source guard whose rule names a type, a member or a module asks what a node resolves to, not
  how it is spelt, and fails on a node it relies on that does not bind: a C# guard binds through
  `RepoCompilation` and `SymbolMatching`, a TypeScript guard of the app through `typeProgram`
  (`src/Web/packages/app/src/lib/test-utils/type-program.ts`)
- Integration tests use `WebApplicationFactory` (see `ApiFactory`) and `SharedPostgres`
  (`tests/Shared/.../SharedPostgres.cs`, migrated once, cloned per fixture): one Testcontainers
  Postgres per test process, or, with `NOCTURNE_TEST_PG` set, databases of the process's own on
  that server

### Running tests locally

Many agents share one machine. Run tests only through `scripts/test-gate.sh`, and only the tests
near your change. The gate holds one of a few machine-wide slots while it builds and tests, puts
every test process's databases on one shared Postgres container (`nocturne-test-pg`, handed to
`SharedPostgres` as `NOCTURNE_TEST_PG`), and prints the summary and the failing tests with the path
of the full log, so a failure never needs a second run to read.

```bash
scripts/test-gate.sh dotnet tests/Unit/Nocturne.API.Tests "FullyQualifiedName~EntryServiceTests"
scripts/test-gate.sh dotnet tests/Integration/Nocturne.API.Tests "FullyQualifiedName~TempBasalCancelIntegrationTests"
scripts/test-gate.sh web src/lib/components/Foo.svelte.test.ts   # browser component tests
scripts/test-gate.sh web-changed                                  # those related to this branch
scripts/test-gate.sh web-unit src/lib/utils/foo.test.ts           # the app's node unit tests
scripts/test-gate.sh guards                                       # every guard, before every push
scripts/test-gate.sh slots                                        # who holds the slots
```

Run `scripts/test-gate.sh guards` before every push, or let the pre-push hook run it: enable it
once per clone with `git config core.hooksPath .githooks` (`git push --no-verify` skips it). It runs
every .NET test tagged `Guard` and the app's node tests that scan its sources, builds only the test
projects holding guards, and skips the build when nothing under `src` or `tests` changed since its
last one. A guard fails on CI about twelve minutes into a run; here the run takes about a minute
and a half with nothing to build. CI's `guards` job runs the same .NET guards straight after `build`.

CI runs no tests, films or CodeQL scan on a draft pull request. The full suites and e2e start when
it is made ready (`gh pr ready`), and again on every push after that, so keep it a draft while you
still change it. On a shared machine leave the full suites to CI: make the pull request ready when
the hostile review starts, so that both run at the same time. Never run an unfiltered `dotnet test`
on a whole solution there. A cloud session has a machine of its own, and runs `full-dotnet` and
`full-web` there while the pull request is a draft. `scripts/test-gate.sh --help` lists every mode.

### End-to-end tests

`e2e/` is a standalone pnpm package (not in the `src/Web` workspace, whose lockfile
`Dockerfile.web` installs with only `src/Web/packages` in the build context). It runs the API
image from the SDK container build and the web image from `Dockerfile.web` in
`e2e/docker-compose.yml`, with Postgres on tmpfs and a fake-vendor server (`e2e/mocks`), then
vitest specs against the API (`e2e/src/api`) and Playwright specs against the web app
(`e2e/src/web`). Each test seeds its own tenant through the dev-only seed endpoints, which the
API image exposes only because the compose file sets `NOCTURNE_ENABLE_DEV_ONLY_ENDPOINTS=true`;
it defaults off. No test anywhere starts Aspire. It runs in CI only. Details, including adding a
fake vendor, are in `tests/README.md`.

## Web Frontend

- **SvelteKit 2** with **Svelte 5** (runes-based reactivity)
- **Tailwind CSS 4** for styling
- **shadcn-svelte** component patterns, including the variables
- **layerchart** for data visualization
- **Zod 4** for schema validation
- Remote functions which wrap around the NSwag client for full type safety
- Uses **pnpm** workspaces (requires Node.js 24+, pnpm 9+)

## Important Code Style Requirements:

- Messages and strings are always on the frontend- that's where our translation layer will live.
- We always use remote functions, never raw requests.
- We use the backend as the source of truth. Abstain from creating frontend models or interfaces that are not derived from the NSwag client.
- We never perform calculations on the frontend.
- We never commit plans or design documents to the repository- these are ephemeral and just create noise in the git history.
- We never use emoji generally, and we prefer Lucide icons over unicode emoji for UI elements.

This repository is set up to use Aspire. Aspire is an orchestrator for the entire application and will take care of configuring dependencies, building, and running the application. The resources that make up the application are defined in `apphost.cs` including application code and external dependencies.

## Comments

A comment earns its place by carrying something a reader could not work out from the code, the
names and the types in front of them. We do not narrate. Restating a signature or a body is not a
weaker comment, it is one to delete.

Delete on sight:

- **Narration** — `// Get the user's timezone` above a call to `GetTimezone()`, or
  `/// <summary>Gets or sets the policy.</summary>` on a property named `Policy`. Keep a `<param>`
  only for a non-obvious default or caller contract.
- **Benefit tails** — "..., so report pages no longer need to paginate every raw reading out."
- **Change history** — "previously this was X", "we now do Y". That belongs in the commit message;
  someone reading the file does not need the diff's story.
- **Step-by-step banners** — `// 1. Load`, `// 2. Filter` over code whose structure already says so.
- **Essays** — a paragraph where a sentence would do. A long comment is right when an invariant is
  genuinely load-bearing, and wrong when it re-derives reasoning.

Rationale lives at exactly one site — the type or method that exists to solve the problem — and
everywhere else refers to it with `<see cref="..."/>`. Repeating an argument across call sites is a
DRY violation in prose, and every copy can drift out of step with the others.

State the non-obvious why, then stop.
