# AGENTS.md

`CLAUDE.md` comes first: what the project is, the commands, the code style, and which comment to read
before you change something. This file adds how to shape code, how to test it on a shared machine and
how to write a comment.

## Key patterns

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

## Testing

- A test that reads the repository (source text, syntax trees, project files, routes) through
  `RepoTree` or a helper over it is a guard: it carries `[Trait("Category", "Guard")]` beside
  `Unit`, on the class or on each such method, and lives under `tests/Unit`. `GuardTraitTests`
  fails on one without it
- A source guard whose rule names a type, a member or a module asks what a node resolves to, not
  how it is spelt, and fails on a node it relies on that does not bind: a C# guard binds through
  `RepoCompilation` and `SymbolMatching`, a TypeScript guard of the app through `typeProgram`
  (`src/Web/packages/app/src/lib/test-utils/type-program.ts`)

### Running tests locally

Many agents share one machine. `scripts/test-gate.sh` holds one of a few machine-wide slots while it
builds and tests, puts every test process's databases on one shared Postgres container
(`nocturne-test-pg`, handed to `SharedPostgres` as `NOCTURNE_TEST_PG`), and prints the summary and
the failing tests with the path of the full log, so a failure never needs a second run to read.

```bash
scripts/test-gate.sh dotnet tests/Integration/Nocturne.API.Tests "FullyQualifiedName~TempBasalCancelIntegrationTests"
scripts/test-gate.sh web src/lib/components/Foo.svelte.test.ts   # browser component tests
scripts/test-gate.sh web-unit src/lib/utils/foo.test.ts           # the app's node unit tests
scripts/test-gate.sh slots                                        # who holds the slots
```

The pre-push hook runs the gate's `guards` mode: enable it once per clone with
`git config core.hooksPath .githooks` (`git push --no-verify` skips it). The mode runs
every .NET test tagged `Guard` and the app's node tests that scan its sources, builds only the test
projects holding guards, and skips the build when nothing under `src` or `tests` changed since its
last one. It builds again when a guard project's binaries changed after that build (after a mutate
run, for example) or no longer match the project that produces them. A guard fails on CI about
twelve minutes into a run; here the run takes about a minute and a half with nothing to build. CI's
`guards` job runs the same .NET guards straight after `build`.

CI runs no tests, films or CodeQL scan on a draft pull request. The full suites and e2e start when
it is made ready (`gh pr ready`), and again on every push after that, so keep it a draft while you
still change it. On a shared machine leave the full suites to CI: make the pull request ready when
the hostile review starts, so that both run at the same time. Never run an unfiltered `dotnet test`
on a whole solution there. A cloud session has a machine of its own, and runs `full-dotnet` and
`full-web` there while the pull request is a draft.

`tests/README.md` describes the end-to-end suite and the shared test database.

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
