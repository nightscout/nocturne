# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Nocturne is a .NET 11 rewrite of the Nightscout diabetes management API with 1:1 API compatibility with the legacy JavaScript implementation. API versions v1, v2, and v3 maintain compatibility with the original Nightscout API; v4 is new.

## Development Commands

```bash
# Start the full stack (API + PostgreSQL + Web + services)
aspire start

# .NET outside the default location: the AppHost's native host needs DOTNET_ROOT
# (the directory holding the real dotnet binary; for Homebrew, libexec)
export DOTNET_ROOT="$(brew --prefix dotnet)/libexec"

# Inspect the running stack (the Aspire dashboard is off by default)
aspire describe
aspire logs nocturne-api
aspire resource nocturne-api restart

# The watercolour library is ryceg/water-ui, vendored as a git subtree in src/Web/vendor/water-ui
# (see "Vendored water-ui"). Its wasm is not committed: build it for live paint, otherwise the
# artwork falls back to baked stills.
cd src/Web && pnpm --filter water-ui build:wasm

# Build solution
dotnet build

# Alerts evaluate only in the Rust cdylib (crates/nocturne-alerts-ffi); the API will not start
# without it. A build packs a local cargo build no older than its sources, else (crates/ with no
# local changes) downloads the one main published for that crates/ tree (alerts-native release),
# else fails rather than pack a stale one. After changing crates/, rebuild it; `aspire start`
# does when cargo is installed:
cd crates && cargo build --release -p nocturne-alerts-ffi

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

# Frontend type checking
cd src/Web/packages/app && pnpm run check

# Lint the frontend before pushing (CI gate: no errors, warnings capped in each package's lint:ci)
cd src/Web && pnpm --recursive --no-bail run lint:ci

# A stack with no tenants (fresh clone, every worktree) seeds a `dev` tenant with
# 30 days of sample data before the web app starts: https://dev.nocturne.localhost:1612
# (worktree ports are dynamic; `aspire describe` lists it as "Dev tenant").
# Seed another loginable tenant (`dev` is taken). Response has url + loginLink.
curl -X POST http://localhost:1610/api/v4/dev-only/admin/seed-tenant \
  -H "Content-Type: application/json" \
  -d '{"slug":"test","displayName":"Test","ownerUsername":"dev","sampleData":true}'

# Seeded sample data stays live: in run mode the API continues each seed's simulation every
# minute (readings, treatments, loop status, heart rate, steps, sleep, device changes). The seed
# records its timeline in the tenant's `sample_data_timelines` row; a tenant seeded
# before that existed stays frozen until re-seeded. Turn it off to keep data as seeded:
Dev__LiveSampleData=false aspire start

# End-to-end smoke of the local stack (seed -> data -> login link -> tenant UI)
dotnet run scripts/dev-smoke.cs

# Auto-login is on by default: the web login page signs in as the tenant's
# first owner instead of showing the passkey UI. Turn it off when testing auth
# itself, and turn off the auto-seed too to reach the first-run wizard. Both
# live under `Dev` in the AppHost appsettings. See the dev-tenant-api skill.
Dev__AutoLogin=false aspire start
Dev__AutoSeed__Enabled=false Dev__AutoLogin=false aspire start

# Aspire dashboard (off by default; or set it in AppHost appsettings/user-secrets)
Aspire__OptionalServices__AspireDashboard__Enabled=true aspire start

# Force the NSwag TypeScript client regen (e.g. during the `aspire start` hot loop)
dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true

# EF Core migrations (must disable NSwag first)
dotnet build -p:GenerateNSwagClient=false
dotnet ef migrations add <Name> -p src/Infrastructure/Nocturne.Infrastructure.Data.Migrations -s src/API/Nocturne.API
```

Aspire orchestrates everything: PostgreSQL, the API, the SvelteKit frontend, and background services. A YARP gateway is the single external HTTPS endpoint; API and Web run as plain HTTP behind it. The AppHost itself does not run under `dotnet watch` (`features.defaultWatchEnabled` is false); in run mode the `nocturne-api` resource is a `dotnet watch` process (`DotnetWatchExtensions`). Method-body edits hot-reload in place; a rude edit restarts only the API process, and Postgres, Web, the gateway and their ports stay up. Changes under `src/Aspire/` need an Aspire restart. Watch builds skip analyzers, the build server, MSBuild node reuse and the OpenAPI XML comment generator (`dev/msbuild/dev-fast.targets`); CI, the IDE and plain `dotnet build` keep them. The API runs with Workstation GC in dev. Publish mode uses the plain project resource.

The codegen pipeline runs in the API build, each step only when it is out of date, so `aspire start` with an up-to-date client skips all of it. NSwag reruns when the API's reference assembly changed, i.e. the public surface (controllers, DTOs, attributes), when `nswag.json` or `Directory.Packages.props` (which pins NSwag) changed, or when `openapi.json` or the client is missing; the Zod, known OAuth clients and remote function steps rerun after it. On its own, the Zod step reruns when a file in `src/Web/utils/generateZodSchemas` changed, the known OAuth clients step when one in `src/Web/utils/generateKnownOAuthClients` changed, and the remote function step when `src/Web/remote-codegen.config.ts` or `src/Web/package.json` (which pins `openapi-remote-codegen`) changed; each also reruns when a file it wrote is missing. `dotnet watch` rebuilds during the hot loop always **skip** it. If you change a controller/DTO and need the TS client to catch up, force a regen with `dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true`. If you come across a roadblock from the `.dll`s being in use, just kill the dotnet processes.

### Generated Files

The API client pipeline output is **gitignored**, not tracked: the NSwag client, its OpenAPI document and the Zod schemas in `src/Web/packages/api-client/src/` (the `@nocturne/api-client` package, imported by the app and the bot), and the remote functions in `src/Web/packages/app/src/lib/api/generated/` with `src/Web/packages/app/src/lib/api/api-client.generated.ts`, which stay in the app because SvelteKit only treats `.remote.ts` files under `src` as remote functions. It's regenerated by the API build (Aspire startup, `dotnet build`), and every CI consumer (docker-publish, sdk-publish) regenerates its own copy. A fresh clone has no client until the first API build — run `aspire start` or `dotnet build src/API/Nocturne.API/Nocturne.API.csproj` before frontend typechecking.

`src/Web/locales/package.json` is a hand-edited workspace manifest (`@nocturne/translations`), not generated, and `hide-generated` leaves it alone.

The Wuchale translations are tracked in git so they're browsable on GitHub; local changes to them are just noise. `pnpm install` in `src/Web` hides them (its `postinstall` runs `hide-generated`, except when `CI` is set, so the sync workflow can still stage them, and outside a git checkout, as in the Docker build), so a build leaves a worktree clean and it can be removed without `--force`:

```bash
cd src/Web && pnpm run hide-generated   # set --skip-worktree on all tracked-generated files
cd src/Web && pnpm run unhide-generated # undo (e.g. before staging a deliberate change)
```

Files covered:
- **Wuchale translations** (`src/Web/locales/`) — `.po` sources synced by CI on string changes; compiled JS outputs regenerated at build time

The Docker Compose bundles (`deploy/docker-compose/`, `deploy/portainer/`) are tracked and not hidden; a checkout that hid them with an older `hide-generated` clears the bits with `pnpm run unhide-generated`. Regenerate them with `dotnet run scripts/publish-release.cs` in any PR that changes an input; the `compose-bundle-drift` job in `tests.yml` fails a PR whose bundle differs from a regeneration.

The install scripts under `deploy/install/`, `deploy/oracle-cloud/` and `deploy/proxmox/` are generated the same way, by the `install-scripts` publish step (`InstallScriptPublisher`). Edit their sources in `src/Aspire/Nocturne.Aspire.Host/install/`, never the copies in `deploy/`. `install.sh` is the installer for any Linux server; `oracle-cloud-install.sh` and `proxmox-install.sh` embed it whole, run it on the instance or in the container, and source it for the shared checks and messages. The secrets `install.sh` generates are the AppHost's secret parameters that carry publish metadata.

`deploy/home-assistant/` is the Home Assistant app repository, written by the `home-assistant-app` publish step (`HomeAssistantAppPublisher`). Its sources are in `src/Aspire/Nocturne.Aspire.Host/home-assistant/`. The step adds `rootfs/usr/share/nocturne/` from the published compose file: every service's environment, the gateway's routes as Caddy routes, the Postgres settings and the generated secrets. A compose change the single-container app cannot reproduce fails the publish.

The sources of both hold no copy of a fact the AppHost declares. A fact they share with it (the image repository, the proxy port, the Postgres major version, the domain pattern) is a `@@NAME@@` that the publisher fills from `PublishedStack`, which the AppHost also declares the stack with; the web image's environment, its import check and the pnpm version that installs its production dependencies are read from `Dockerfile.web`. A placeholder without a value fails the publish.

To stage translation changes after editing `.po` files or adding new strings, use `pnpm run translations:stage` (it unhides the locales files, then stages them).

The `--skip-worktree` bits may be cleared by git during branch switches that touch those files. Re-run `hide-generated` (or `pnpm install`) if any of the above reappear in `git status`.

### Vendored water-ui

`src/Web/vendor/water-ui` is ryceg/water-ui, vendored as a squashed git subtree. It is not a
submodule: git refuses to remove a worktree whose submodule was ever initialized without
`--force`, so with one no finished worktree could be removed cleanly. Change water-ui upstream,
then take the update into nocturne:

```bash
git subtree pull --prefix=src/Web/vendor/water-ui https://github.com/ryceg/water-ui.git main --squash
```

`git subtree pull` finds the previous import by the `git-subtree-dir`/`git-subtree-split` commit
it left in history, so a pull request that adds or updates the subtree must merge with a merge
commit, not a squash merge. A squash merge drops that commit from `main`, and the next pull then
fails or merges against the wrong base. Edits made in place under `vendor/water-ui` do not reach
upstream; `git subtree push --prefix=src/Web/vendor/water-ui https://github.com/ryceg/water-ui.git <branch>`
sends them to a branch there.

### Worktrees

Git worktrees are supported. In the main checkout, `aspire start` uses persistent Postgres (named volume, pgAdmin at `http://localhost:1611`), binds the gateway to `https://nocturne.localhost:1612` (tenants at `https://<slug>.nocturne.localhost:1612`), and pins nocturne-api to `http://localhost:1610`. In a worktree, Postgres is automatically ephemeral (anonymous volume, no pgAdmin) and ports are dynamic.

On Windows, deep worktree paths can push `Nocturne.Desktop.Tray`'s extracted WindowsAppSDK files past MAX_PATH, and a root `dotnet build` then fails with MSB3030 "could not copy ... because it was not found". The tray project tolerates a checkout root of about 124 characters. Beyond that, enable long paths (`HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\LongPathsEnabled = 1`, admin) or use a shorter worktree path.

**Always use `--isolated` when running Aspire from a worktree** to avoid dashboard port collisions with the main instance:

```bash
aspire run --isolated
```

`--isolated` randomizes all Aspire infrastructure ports (dashboard, OTLP, resource service) and creates isolated user secrets. Without it, the worktree shares `launchSettings.json` ports with main and will fail to start if main is already running. It overrides only the `ASPIRE_*` endpoint variables, so the AppHost's `launchSettings.json` must use those names: a legacy `DOTNET_RESOURCE_SERVICE_ENDPOINT_URL` or `DOTNET_DASHBOARD_OTLP_ENDPOINT_URL` wins over the randomised port and collides across worktrees.

To force persistent mode in a worktree (e.g. long-lived debugging): `NOCTURNE_DB_PERSISTENCE=persistent aspire run --isolated`.

## Architecture

Nocturne follows Clean Architecture.

```
src/
├── API/Nocturne.API             # ASP.NET Core REST API (controllers for v1-v4 + admin)
├── Aspire/                      # .NET Aspire orchestration (AppHost, ServiceDefaults, Hosting)
├── Connectors/                  # Data source integrations (Dexcom, Glooko, Libre, etc.)
├── Core/
│   ├── Nocturne.Core.Clinical   # Clinical calculators (statistics, IOB/COB, sleep)
│   ├── Nocturne.Core.Contracts  # Service interfaces
│   ├── Nocturne.Core.Models     # Domain models
│   └── Nocturne.Core.Constants  # Shared constants
├── Infrastructure/              # EF Core data access, caching, security
├── Gateway/Nocturne.Gateway     # Edge reverse proxy image for self-hosted stacks
├── Services/                    # Background services (demo data, etc.)
├── Portal/                      # Marketing website
└── Web/                         # pnpm monorepo
    └── packages/
        ├── api-client/          # @nocturne/api-client - generated NSwag client and Zod schemas
        ├── app/                 # @nocturne/app - SvelteKit frontend
        ├── bot/                 # @nocturne/bot - bot framework for Discord et al.
        ├── portal/              # @nocturne/portal - SvelteKit portal frontend
        └── bridge/              # @nocturne/bridge - SignalR to Socket.IO bridge
```

### API Client Generation Pipeline

Four-stage pipeline runs as MSBuild post-build targets on the API project. The last three read only what NSwag writes:

1. **NSwag** generates OpenAPI spec → TypeScript client interfaces (`nswag.json`)
2. **Zod schema generator** creates validators from the OpenAPI spec and the client's enums
3. **Known OAuth clients generator** writes the list of known clients from the OpenAPI spec
4. **openapi-remote-codegen** generates SvelteKit server remote functions from controller endpoints marked with [RemoteQuery], [RemoteCommand], or [RemoteFormData] attributes

The NSwag client, OpenAPI document, Zod schemas and known OAuth clients land in `src/Web/packages/api-client/src/`; the remote functions land in `src/Web/packages/app/src/lib/api/generated/`. The MetadataController exists solely to expose types to NSwag that aren't otherwise reachable through endpoints.

### Timestamp Handling

Domain models use **mills-first** timestamps. `Entry.Mills` (Unix milliseconds) is the source of truth; `Entry.Date` and `Entry.DateString` are computed properties.

### Sign-in and sessions

Every sign-in a person makes (passkey, OIDC, TOTP code, invite, creation link, first-run setup)
completes through `SignInCompletion` (`Services/Auth/SignInCompletion.cs`): admission, the
second-factor gate, the session, last-login and the `Login` audit row, in that order.
`ApplySignInAsync` turns its outcome into cookies. A first passkey (access request, member invite,
creation link, first-run setup) is enrolled through `PasskeyEnrolment`, which stores it, runs the
flow's join, signs in through `SignInCompletion`, makes the first recovery codes and has the cookies
written, in that order; what it undoes follows from the `EnrolmentStanding` the join answers with,
never from the flow. `SessionIssueAllowlistTests` pins who else may call `IssueSessionAsync` (login
handoff, the demo member, the dev-only controllers), who names the `Login` code the handoff redeems,
who holds the `refresh_tokens` store or writes a row, and who mints an access token.
`SignInCompletionAllowlistTests` pins who writes last-login, the `Login` row, a step-up token or the
session cookies, and who builds the attempt, the admissions and the second-factor proof the module
takes on trust. When one fires, send the new path through `SignInCompletion` and allowlist it with
its reason: the proof it holds, or why it is not a person's sign-in.

## Database

- **PostgreSQL** via Entity Framework Core: a squashed baseline plus every migration since the last release (see [Migration baseline](#migration-baseline))
- Domain models → Database entities via mappers in `Infrastructure.Data/Mappers/`
- EF migrations live in `Nocturne.Infrastructure.Data.Migrations`, which no project references at compile time; the API loads it at runtime from its output directory (so `dotnet watch` never loads the migration Designer files). `dotnet watch` does not see that directory, so after adding a migration restart the API: `aspire resource nocturne-api restart`
- Database work before the API serves lives in `DatabaseStartup` (`Services/Database/`), as the steps of a `DatabaseSteps`. `ApplyAsync` is what brings the database up to a build: migrations, the reconcilers derived from code, the configuration check, and the data passes that rewrite rows into the format the build reads. The `migrate` verb runs it alone and exits 1 when any part did not finish. A start runs every part of it in both modes but the migrations, which `PostgreSql:StartupMigrations=Verify` only checks, and under Verify refuses to serve when a data pass did not finish. A database a newer build migrated (an applied migration newer than the build's newest) keeps that build's reconcilers and rows; an applied migration the build lacks that is older than its newest was removed from the code, and is only named in a warning. `StartAsync` adds what belongs to the process (connector resets an older version left live, under Verify only once they are 6 hours old; OIDC sync). New work that changes the database for a build is a step of `ApplyAsync`; a part that can leave work undone reports it, since a log line saying "the next start" is true only if something runs it then
- Tables use snake_case (`entries`, `treatments`)
- UUID v7 for new records; `OriginalId` preserved for MongoDB migration compatibility
- Row Level Security for multitenancy

### Write-back effect of database steps

Write-back sends a person's change up to Nightscout; a migration's data pass, a startup data pass and
a scheduled repair or merge job send nothing, so Nightscout keeps the copy it was sent
(`docs/postgres/write-back-effect.md`). Every migration after the baseline, every `IScheduledJob` and every
startup data pass (the types `DatabaseStartup.Production` calls under `ProtectKeyRing` and `RunDataPasses`)
whose source writes a table write-back sends carries `[WriteBackEffect(kind, "reason")]`. Those tables are
the entities that implement `IWriteBackTracked` or `IWriteBackFingerprinted` and the ones behind the profile
and food documents write-back upserts (`V3CollectionTables`). The step touches no sent row, changes sent rows
locally (fields named, and whether they include insulin, carbs, time, duration or rate, which is what a later
outbox would send), changes their identity while write-back still resolves the old upstream identity, or loses
it (`LosesSentIdentity`: a known gap, the reason cites its open issue, and a job may use it only if named in
`MayLoseIdentity`). A step that writes `legacy_id`, `original_id` or a fingerprint is never a local change.
`WriteBackEffectDeclarationGuardTests` (migrations, read through `MigrationSourceFiles.UpAndItsSql` like the
overlap guard) and `WriteBackEffectJobGuardTests` (jobs and passes) read the sendable tables from the EF model and
the writes from source with `WriteBackWrites`; each detection path has a self-test. The connector poll services and
the Nightscout import (`MigrationRunJob`) are out of scope: they sync, and the echo rules govern how they meet sent
rows. The guards do not see a write through a helper outside a migration's class, a job's write more than one type
away (an extension method is followed by name, one level; a member of a C# 14 `extension(...)` block is not), SQL
built at run time, an identity written by a class a job only calls into, or whether a reason is true; a write to a
table the guard cannot name is read as a write of a sendable one. The reviewer reads each reason against the code.

### Record writers

Every table in `V4RecordTables.All` carries `writer_grant_id` (`IWriterStamped`): the
`oauth_grants` id of the credential that inserted the row, stamped on insert by
`NocturneDbContext` from the scope's audit actor (`AuditContextExtensions.GrantId`) and never
changed afterwards. It is null for a row a connector, a background job or a signed-in member
wrote. `data_source`, `device` and `app` hold what the uploader said about itself, which differs
per record type for one app, so the connections list (`ConnectionService`,
`GET /api/v4/services/connections`) groups by the writer and treats those strings as the streams
inside a connection. A new record table implements `IWriterStamped`.

### A person's edits of a connector's record

A field a signed-in person changes on a connector's bolus, carb intake, BG check or device event keeps their
value: a sync and a time zone re-import leave it, also when the source later corrects it, and every other field
follows the source. `PersonEdits` holds the rule and the fields of each table, and `edited_fields` on the row
names the changed ones. Every repository write that maps a record onto a stored row goes through
`V4RepositoryBase.WriteOnto`, which applies it. The audit actor says who writes (`AuditContextExtensions.IsPerson`, `IsSystemWriter`): a
credential with a grant is an app or an uploader, never a person. A new column of one of these tables goes into
`PersonEdits` or into the list of `PersonEditsTests` that follow the source.

### Migration baseline

The first migration, `<id>_Baseline`, is every migration up to the last one of a
release (now v0.3.0) squashed into the SQL pg_dump takes of a database migrated
that far (`<id>_Baseline.sql`, embedded). It keeps the id of the last migration it
replaces, so an instance on that release or later already has it recorded and
skips it, and a fresh database runs it and then every later migration.

That release is the oldest one the current build upgrades from. An instance
migrated by an older one has neither the baseline nor the migrations it replaced,
so `EnsureReachesBaselineAsync` refuses it at startup, before applying anything,
and names the release (and its image tag) to run first. The squashed migrations,
and their tests, are still readable at the tag.

Each release upgrades only from the release before it. Once release N is tagged,
squash `main` to N's last migration, so N+1 upgrades from N or later; never squash
to a migration only `main` has, since an instance on the release has to hold the id
the baseline reuses. N+1's release notes state that minimum. An instance that
cannot finish N's migrations cannot be rescued by a later release either: the fix
has to ship as a patch release of N.

```bash
dotnet run scripts/squash-migrations.cs -- squash <last-migration-id-of-N> <vN>
dotnet run scripts/squash-migrations.cs -- verify   # dumps a fresh baseline database and diffs it
```

Then delete the tests that seed before a squashed migration, and the guard
allowlist entries that name one. A branch holding a migration dated before the
baseline must regenerate it, or it sorts ahead of the baseline on a fresh database.

### Overlap declarations

Every new migration carries `[OverlapSafe]` or `[NotOverlapSafe("reason")]` (on the class
`dotnet ef migrations add` generated): whether every older version this build upgrades from keeps
working while it runs on the migrated schema. Operators who start a new version beside the old one
read the pending migrations' declarations with `migration-plan` and stop the old version first when
any is not safe. Additive changes are safe; a drop, a rename or a type change never is, even of
something the previous version stopped using; a rewrite of existing rows or a changed policy on an
existing table is not. A change to the passes or the reconcilers in `DatabaseStartup.ApplyAsync`
ships with a migration declared like any other, which `DataPassPinTests` enforces; a new tenant
table only adds its line to `SharePoliciesWhenAdded`. `MigrationOverlapDeclarationGuardTests` reads
`Up` and the SQL constants it names, enforces the declaration, refuses `[OverlapSafe]` on a removal,
a dropped unique key or a type change whatever the reason, and asks for a reason when a safe
migration alters, constrains, writes, runs SQL it cannot read as additive or calls a helper (a
non-unique `ConcurrentIndexBuilder.Build` is not one). The rule and what the guard cannot see are in
`docs/postgres/overlap-safe-migrations.md`.

### Array filters under auto-prepare

The runtime pool auto-prepares, so a statement run ten times on one connection may get a generic
plan, which treats an array as a parameter: `= ANY(@ids)` is then searched end to end for every row
tested (PostgreSQL hashes only an array it was given as a value), and `unnest(@ids)` is estimated at
ten rows. On tables without statistics, as after a first large import or a restore, both shapes run
tens to hundreds of times longer from that tenth run, and a lock that joins its array can pass the
statement timeout. A transaction that filters by an id list as long as the data (a source's rows, a
chunk of them, the groups they lead) calls `ArrayFilterPlans.PlanForEachArrayAsync` first, which plans
the rest of that transaction for its values (`SET LOCAL plan_cache_mode`). The soft delete, the restore,
the flag repair, the dedup merges and the prune of single links do. A filter by a handful of values needs
nothing: no plan hashes fewer than nine. A long read with no transaction goes through
`ReadPlannedForAsync`, which opens one for it, as the flag audit does for each page.
The duplicate lookups of a page (`GroupLinksAsync`, `LiveMembersAsync`, `GoneIdentitiesAsync`,
`ReachedSpansAsync`) open such a transaction themselves, from 100 ids
(`ArrayFilterPlans.PlannedLookupLength`). `LookUpPlannedForAsync`, which they use, leaves a transaction
that is already open as it is.

### Unique indexes over existing data

Migrations run on API startup, so a `CREATE UNIQUE INDEX` (or `unique: true`
`CreateIndex`, or an added unique constraint) that trips over rows the database
already holds fails the whole chain and crash-loops the API — with no
self-service way out for a self-hosted instance. The instances most likely to
carry pre-index duplicates are the ones upgrading across several versions.

**Every unique index over a table the migration did not create in that same
migration ships with a loser-cleanup step earlier in the same `Up`.** Soft-delete
(or delete) all but the winner of each duplicate key first;
`20260818102940_AddTenantScopedLegacyIdIndexesToSnapshots` (in the baseline now;
read it at the v0.3.0 tag) is the worked example, including the per-tenant
`set_config` loop that FORCE ROW LEVEL SECURITY requires.
A table created in the same migration is exempt — it holds no rows yet, and a
cleanup there would be dead code.

`UniqueIndexDeduplicationGuardTests` is a backstop for this rule, not the rule.
Know what it actually checks before trusting it:

- **Presence and ordering per migration, not per index.** It wants one live
  duplicate-ranking statement somewhere in `Up` ahead of the *first* unique index
  over a table the migration did not create. A single cleanup — even one for an
  unrelated table — clears every index in that migration. It runs no SQL and
  proves nothing about correctness.
- **Only the house idiom is recognised**: `row_number() OVER (PARTITION BY …)`
  plus a soft delete or a delete (for `oauth_grants` only, `UPDATE oauth_grants … SET
  revoked_at` is its soft delete). A correct cleanup written another way is a false
  red. Widen the migration to the idiom, not the guard to the migration.
- **Shapes it cannot see**, which review has to catch: `CREATE TABLE IF NOT
  EXISTS` naming a table that already exists, which spoofs the new-table
  exemption; an unnamed `CREATE UNIQUE INDEX ON …`; and a cleanup that cannot run,
  e.g. wrapped in `IF false`.
- **Two of its detection paths redden nothing if they break.** Only the
  `ConcurrentIndexBuilder.BuildUnique` path fires on a live migration the guard
  judges. The fluent `unique: true` `CreateIndex` fires only on a table created in
  the same migration (`AddJobLedger`), which is exempt, and raw-SQL `CREATE UNIQUE
  INDEX` has no live example in an `Up` since the baseline. Breaking either regex
  leaves the suite green. Treat them as unexercised. The key-constraint shapes are
  pinned by the self-tests of `ConcurrentIndexBuildGuardTests`, and the raw
  `ADD CONSTRAINT … PRIMARY KEY USING INDEX` also by
  `TheGuardSeesTheKeyConstraintsOfARealMigration`, which reads it off a real migration.
- **A concurrent unique index goes through `ConcurrentIndexBuilder.BuildUnique`**
  (`ConcurrentIndexBuildGuardTests` forbids writing `CREATE UNIQUE INDEX CONCURRENTLY` in a
  migration). The guard reads its table off the `ON <table>` in the definition, and
  `TheGuardSeesAConcurrentUniqueBuild` keeps that pattern from silently stopping to match.
- **An index on a table the migration did not create goes through `ConcurrentIndexBuilder.Build`**,
  replacing the `CreateIndex` that `dotnet ef migrations add` generates, which blocks writes for the
  whole build. `ConcurrentIndexBuildGuardTests` fails a plain `CreateIndex` or a named raw
  `CREATE INDEX` on one; a migration that shipped before the guard is named in its allowlist. It
  does not see an unnamed `CREATE INDEX ON …`, or SQL that `Up` takes from outside its own body.
- **A unique or primary key constraint on a table the migration did not create goes through
  `ConcurrentIndexBuilder.BuildUnique`, then `ADD CONSTRAINT … USING INDEX`.** The direct forms
  (`AddUniqueConstraint`, `AddPrimaryKey`, raw `ADD CONSTRAINT … UNIQUE (…)` or `PRIMARY KEY (…)`)
  build their own index under an `ACCESS EXCLUSIVE` lock that blocks reads too.
  `ConcurrentIndexBuildGuardTests` fails them, with the created-table exemption and no allowlist,
  since no migration since the baseline needs one. Both guards read the constraint shapes from
  `MigrationSourceFiles.KeyConstraintsIn`, which also reads each clause of a multi-clause `ALTER TABLE`
  and a column added with `UNIQUE` or `PRIMARY KEY`. It does not see an `ADD CONSTRAINT … EXCLUDE`,
  which builds an index and has no `USING INDEX` form, a clause that follows a `;` inside its
  statement, or a key after a comma inside a literal or a quoted name (`DEFAULT 'a,b' UNIQUE`). It reads a key word in a column default (`DEFAULT 'UNIQUE'`) as a key.

An index whose table it cannot read off the call — an interpolated `{table}` hole,
or a loop variable — is reported rather than skipped, so the multi-table loop the
worked example is written in stays visible. Clearing that report means unrolling
the loop so both the `CREATE TABLE` and the index name the table literally; naming
only the index still reports, because the exemption cannot match a create it also
cannot read. A schema qualifier is not a cause — `public.x` resolves to `x` on
both sides, so a schema-qualified new table is exempted like any other.

The migrations that predated the rule are in the baseline, whose script the guard
does not read. Its one allowlist, `WidenedPrimaryKeyMigrations`, holds migrations
whose unique builds become a primary key that contains the old one.

### Row Level Security

Tenant-scoped tables enforce isolation via PostgreSQL Row Level Security.
Two roles are used:

- `nocturne_migrator` — owns the schema, runs migrations. NOSUPERUSER NOBYPASSRLS.
- `nocturne_app` — runtime DbContext pool. Owns nothing. NOSUPERUSER NOBYPASSRLS.
- `nocturne_web` — SvelteKit web app's bot-framework state (`chat_state_*`
  tables created on first run by `@chat-adapter/state-pg`). Owns only those
  tables. NOSUPERUSER NOBYPASSRLS. The `chat_state_*` tables are
  intentionally NOT tenant-scoped and NOT covered by RLS — they're keyed by
  chat-platform IDs (Discord user ID, Telegram chat ID, etc.) and hold no
  PHI. PHI is only ever fetched over HTTP through the Nocturne API, which
  enforces RLS server-side. NOBYPASSRLS on the role is defense in depth.

FORCE ROW LEVEL SECURITY is enabled on every tenant-scoped table, so even
the migrator obeys policies. **Data migrations cannot SELECT or UPDATE
tenant-scoped tables without first setting the tenant context**:

    SELECT set_config('app.current_tenant_id', '<uuid>', false);
    -- then query/update

Schema-only migrations (CREATE/ALTER TABLE, CREATE INDEX, etc.) are
unaffected. If a data migration needs to touch multiple tenants, loop over
tenants and set the GUC per iteration.

Roles are created by `docs/postgres/container-init/00-init.sh` (container
init, bind-mounted into the Postgres container) or
`docs/postgres/bootstrap-roles.sql` (bring-your-own PostgreSQL, run once
manually as superuser). The BYO script is intentionally NOT in the
container-init directory — it refuses to run with placeholder passwords
and would abort container startup if Postgres picked it up. Never GRANT
BYPASSRLS to either role.

#### Tenant read context

A context reaches the database as one reader. `TenantReadContext` (internal, one per DI
scope) reads the scope's `ITenantAccessor`, `ICategoryReadContext` and `IAuditContext`
**live**; every `NocturneDbContext` of the scope holds it, and its carrier properties
(`TenantId`, `SubjectId`, `IsShareContext`, `VisibleCategories`, `ShareFullHistory`,
`HistoryClamped`, `AuditContext`) are getters over it. The EF tenant query filter, ownership
stamping on save, the mutation audit interceptor and the `TenantConnectionInterceptor` all
read those properties, so a context created before authentication sees the share CSV and
the clamp once they are resolved. Nothing outside Infrastructure can set them.

Every context comes from `INocturneDbContextFactory`:

- `CreateAsync` — the scope's reader, including its resolved tenant.
- `CreateForTenantAsync(tenantId)` — pins the tenant in place of the scope's.
- `CreateForSubjectAsync(subjectId)` — no tenant; sets `app.current_subject_id`, which the
  `subject_pin` policy on `subjects`, `tenant_members` and `refresh_tokens` reads: a pinned
  context sees only that subject's rows there, and a context with the GUC unset sees all of them.
  Its callers are the tenant switcher, the caregiver overview and membership enumeration.
- `CreatePlatformAsync` — no tenant, no subject, for platform tables.

A pin replaces only the tenant or subject: share, clamp and audit state always come from the
scope, so a pin can narrow what a reader sees but never widen it. The one exception is
`CreateSystemPinnedAsync(tenantId)`, a tenant pin that reads as no reader, for an allowlist of
instance-level reads (members of `TenantSetupMiddleware`, `PasskeyController` and
`InstanceSetupState`, and the public year-in-review read in `WrappedPublicReader`; pinned per member by
`SystemPinnedAllowlistTests`). Its remarks give the
reason. A singleton needs no system pin: its root-resolved factory already reads as no reader.

The factory is transient. Resolved from the root (singletons, hosted services, middleware
constructors) it has no scope, and its contexts read fail-closed defaults: empty tenant,
not a share, null CSV, no clamp, no audit actor. A root-resolved factory never reads a
request's state, and nothing reads `HttpContext` for it. A write that outlives its request
(fire-and-forget) uses a root-resolved factory and pins the tenant from a captured value,
never the request's factory: that one reads the request's scope after it is disposed. The raw
`IDbContextFactory<NocturneDbContext>` stays registered for Infrastructure's own use only.

No `NocturneDbContext` is registered in DI. Each method opens its own
(`await using var db = await _contexts.CreateAsync(ct)`), and nothing tracked and no
`IQueryable` leaves it. Writes that must commit together, or share an advisory lock or a
transaction, share a caller-owned `DbUnitOfWork`: the owner opens it and hands it to each
writer taking part (`AlertTrackerRepository`/`TrackerRepository` take one in their
constructor; `AlertRuleRearm.SaveAndClearAsync` takes one). `PerOperationContextGuardTests`
keeps contexts and the raw factory out of constructors and scope lookups outside
Infrastructure, and `ServiceProviderValidationTests` builds the real API registrations with
`ValidateOnBuild` and `ValidateScopes`, which `Program.cs` enables only in Development.

A scope opened in code reads as no one: not a share and not clamped, and the clamp fails
open. `TenantJobScope` (Infrastructure.Data) opens a job's scope with the audit actor
system-attributed:

- `OpenFor(provider, reader, actor)` for work done for a caller. `TenantReader.Of(scope)`
  captures the caller's tenant, share, CSV, full history and clamp as values, so it also
  survives a fire-and-forget job; `ClampedToDay` only narrows it, and `ForTenant` swaps only the
  tenant, for a caller that has checked the reader may see it. Compression-low detection, the dedup
  job and `TenantOverviewService` go through it. `CarryInto` sets a reader only on a scope that
  still reads as no one. On `/hubs` requests `ReaderRecordingMiddleware` records the reader in
  `HttpContext.Items`, which survive the copy SignalR makes of a long-polling request;
  `TenantHubFilter` sets that reader (`HubConnectionReader`, narrowed by an in-band clamp) and the
  connection's audit actor (`HubConnectionActor`, the in-band credential once one is granted) on
  every invocation scope and on the long-polling copy's scope.
- `Open(provider, tenant, actor)` reads as no one, for hosted loops, startup and
  request-started work that returns nothing it read. `ChildScopeGuardTests` pins every member
  that calls it, opens a raw `CreateScope`/`CreateAsyncScope`, or calls a helper returning such a
  scope, grouped by reason.

A request that works for other tenants does it in such a scope per tenant rather than moving
its own accessor, since every context of the request would follow.

The GUCs are written when a connection opens, so a connection held open keeps the state it
opened with; `PinTenantAsync` is for that case (see the `TenantReadContext` remarks).

The pool every context opens skips Npgsql's session reset on pool return, so the interceptor
writes every GUC on every open (an absent tenant or subject as `''`, which every policy reads as
unset through `NULLIF`). Raw ADO.NET resolves `NpgsqlDataSource`, a separate pool that keeps the
reset, and `SessionStateGuardTests` bans other session-level state in app SQL.

#### Per-category public-share RLS

Public share links (`{token}.share.{domain}`) serve an anonymous viewer who may
see only the categories the tenant's Public subject was granted. On top of the
`tenant_isolation` policy, every tenant-scoped table carries a second,
**RESTRICTIVE FOR SELECT** policy (`share_category_read`) gating reads by category
and by history window:

    USING ( once( current_setting('app.is_share', true) IS DISTINCT FROM 'true'
                  OR '<governing_scope>' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')) )
        AND ( once( NOT ( ( current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                            AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true' )
                          OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true' ) )
              OR "<recency_column>" >= now() - interval '24 hours' ) )

`once(test)` stands for `(SELECT CASE WHEN test THEN true END) IS NOT NULL`, which PostgreSQL evaluates
once per query (`ShareRlsPolicy.OncePerQuery`). A bare `current_setting` in a policy runs again for every
row, which made a year's read of sensor glucose four to six times slower. `tenant_isolation` is still
written bare: with the `tenant_id = …` that every EF tenant query carries, PostgreSQL tests the setting once.

(The recency conjunct appears only on tables with a recency column in
`ShareDataCategories.RecencyColumns`; catalog tables with no per-row time, e.g.
`foods`, carry just the category gate, and a table with no governing scope carries
only the `is_share` test, so it is hidden from shares and never clamped for members,
unless `ShareDataCategories.HiddenRecencyColumns` gives it a recency column
(`notes`, `lab_hba1c_results`, ...; `compression_low_suggestions`, `body_weights` and
`system_events` by Unix-millisecond columns listed in `UnixMillisRecencyTables`): then it is
hidden from shares and clamped for members. A hidden table of
spans in `ShareDataCategories.HiddenSpanEndColumns` (`state_spans`, `sleep_sessions`,
`alert_instances`, `tracker_instances`, `in_app_notifications`, ...) is clamped by
overlap instead, `("end_timestamp" IS NULL OR "end_timestamp" >= now() - interval
'24 hours')`, so a profile switch or pump mode still running stays visible to a
clamped member however long ago it started; clamping it by start would leave the
therapy resolvers on the default profile. A hidden table whose rows are parts of a parent row,
in `ShareDataCategories.HiddenParentRecency` (`treatment_foods`, `sleep_stages`,
`sleep_biometric_samples`, `alert_excursion_mutes`, `alert_deliveries`), is shown exactly
while the clamp shows its parent, by an `EXISTS` on the parent.
A hidden table in `ShareDataCategories.PartlySharedTables` is the exception: a share reads the rows
of one category of it under a scope and its window, and no other row. `state_spans` is the only one,
for its `DataExclusion` periods under `glucose.read`, so that a share's statistics are the owner's.
The policy hides rows, not columns, so `StateSpanRepository` serves a share each period's kind and
clipped bounds only, and a read of the table outside it must serve no more.
`ShareDataCategoriesGuardTests` fails on a tenant-scoped table that is neither
shareable, clamped, nor listed as deliberately unclamped.
`IS [NOT] DISTINCT FROM` keeps the clamp test non-null when a GUC is unset.)

The clamp limits reads, not writes, but PostgreSQL checks the rows an `INSERT … RETURNING` or
an `UPDATE … WHERE` writes against SELECT policies, so a clamped member recording a row dated
before the window would be refused (42501). `NocturneDbContext.SaveChangesAsync` lifts the
clamp, local to the save's transaction, for a save that only inserts; any other lifted write goes
through `HistoryClampLiftExtensions`, whose callers `HistoryClampLiftAllowlistTests` pins. It also
lifts reads whose rows feed only an internal decision (the dedup repick and matching) and never
reach the caller.

Four extra GUCs carry the reader's state to the connection (written by
`TenantConnectionInterceptor` on every open, unconditionally, from the tenant read context):

- **`app.is_share`** — `'true'` for a public share, else `'false'`. Marked **pre-auth**
  at tenant resolution (`ICategoryReadContext.MarkShare`).
- **`app.visible_categories`** — CSV of the share's governing read scopes
  (`glucose.read,treatments.read,…`), resolved **post-auth** by `AuthenticationMiddleware`.
  A share connection that opens before it is resolved carries no CSV and is **denied** all
  categorized data (fail-closed).
- **`app.share_full_history`** — `'true'` when the share's Public membership has
  `limit_to_24_hours = false`, resolved post-auth with the CSV; a share connection without it
  is **clamped to the last 24 hours** of every time-series category (fail-closed).
- **`app.history_clamped`**: `'true'` when `ICategoryReadContext.IsHistoryClamped`:
  a share without full history, or an authenticated member or credential whose
  `AuthContext.LimitTo24Hours` resolved true (membership flag OR credential flag,
  combined in `MemberScopeMiddleware`, which calls `ICategoryReadContext.ClampMemberHistory`).
  Unlike the share clamp it is **fail-open**: a connection that never sets it is not
  clamped, so owners, members without the flag and background jobs read full history. A
  member who is an owner or holds `tenant.settings`
  (`MemberScopeResolver.IsExemptFromHistoryClamp`) cannot be given the flag, and a
  membership row that holds it anyway is ignored. A clamped caller cannot mint anything
  wider than itself: invites, direct grants, guest links and OAuth consents inherit its
  clamp, and it may not lift another member's clamp or give a share full history
  (`HttpContext.IsCallerHistoryClamped`).

Design notes:

- **`is_share`-gated, fail-closed-for-shares.** A non-share (`is_share` ≠ `'true'`)
  is never category-restricted, and is history-clamped only when `app.history_clamped`
  says so. That means no platform blackout, and a rollback to an image that
  doesn't set the GUCs returns to status-quo (over-share on owner-minted links)
  rather than locking everyone out. A share with a missing/empty CSV is denied all
  categorized data (`'x' = ANY(NULL/{''})` → not true).
- **Single source of truth.** `ShareDataCategories` (Core) maps each shareable read
  scope to the tables it governs. `ShareRlsPolicy` + the startup reconciler
  (`DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync`, run under the
  migrator role after migrations) (re)create the policy on every tenant-scoped
  table from that map — so a new entity gets a policy on the next boot, and a table
  with no governing scope is **hidden from shares** (fail-safe). A guard test asserts
  every `ITenantScoped` table is classified.
- **Response-cache invariant.** RLS gates the DB read, not a cache hit, so any
  `[ResponseCache]`d share-reachable read is safe only because a share is its own
  subdomain (per-tenant Host cache key, `UseForwardedHeaders` before
  `UseResponseCaching`), and a public-scope toggle has up to a 60s staleness window.
  A response whose body is additionally narrowed per *caller scope* cannot use the
  shared cache at all — its key is only host + query + `Cookie`, so a credential
  presenting neither a cookie nor an `Authorization` header (the legacy `api-secret`
  header) would be served another credential's unredacted body. The 24-hour history
  clamp narrows every time-series read per caller in the same way (a clamped and an
  unclamped `api-secret` caller share a key), so every `[ResponseCache]`d tenant read
  declares `ResponseCacheLocation.Client`, or `NoStore`. `ResponseCachePolicyTests`
  asserts no `[ResponseCache]` attribute on a controller action allows the shared
  cache; headers a controller writes by hand are outside what it checks. Hand-set
  `Cache-Control` headers follow the same rule: a tenant data read is never `public`
  (V3 reads send `private, max-age=60`, pinned by `V3CacheControlTests`).
- **PHI cache invariant.** The same holds for application caches. Every cross-request
  cache of data read under RLS goes through `ITenantCache`, which keys it
  `tenant:partition:demo:key`. The partition (`IReaderCachePartition`) names the readers
  who see exactly the same rows: owners and unclamped members share `full`, each
  full-history share's category set is its own partition, and a history-clamped reader
  has none, so it neither reads nor writes. No cache reads the clamp or builds a tenant
  key itself, and invalidation clears a key family across every partition. What a value
  in `full` may contain is stated on `ITenantCache`. The one exception is
  `StatusService`'s `status:system` key, which varies by whether the caller is
  authenticated rather than by the rows it can read. A read that fans out in a fresh DI
  scope (`TenantOverviewService`) opens it with `TenantJobScope.OpenFor`, so the scope's
  partition is the caller's.

## Testing

- **xUnit** + **FluentAssertions** + **Moq**
- Tests mirror source structure: `tests/Unit/Nocturne.{Project}.Tests/`
- `[Trait("Category", "Integration")]` for integration tests
- `[Trait("Category", "Guard")]` beside `Unit` on every test that reads the repository (see
  `GuardTraitTests`); `scripts/test-gate.sh guards` runs them all, and so does the opt-in pre-push
  hook (`git config core.hooksPath .githooks`)
- Integration tests use `WebApplicationFactory` (see `ApiFactory`) and `SharedPostgres`
  (`tests/Shared/.../SharedPostgres.cs`, migrated once, cloned per fixture): one Testcontainers
  Postgres per test process, or, with `NOCTURNE_TEST_PG` set, databases of the process's own on
  that server
- `e2e/` runs the production images in docker compose with vitest and Playwright specs; see
  `tests/README.md`. No test starts Aspire. It runs in CI only.

### Running tests locally

Run tests only through `scripts/test-gate.sh`, and only the tests near your change: see "Running
tests locally" in `AGENTS.md`.

## Web Frontend

- **SvelteKit 2** / **Svelte 5** (runes), **Tailwind CSS 4**, **shadcn-svelte**, **layerchart**, **Zod 4**
- **pnpm** workspaces (Node.js 24+, pnpm 11: the version is `packageManager` in `src/Web/package.json`, and `PnpmVersionPinTests` pins the places that cannot read it; `pnpm-workspace.yaml` is written for v11 and `pnpm install --frozen-lockfile` fails the lockfile check on pnpm 10)

## Local Container Build

`scripts/build.cs` (run via `dotnet run scripts/build.cs`) mirrors the CI pipeline locally: restores .NET, generates the API client (NSwag + Zod + remote codegen), verifies generated files, and builds both containers. Without `--push`, images are loaded into the local Docker daemon. `scripts/publish-release.cs` generates the production Docker Compose bundle (compose + `.env.example` + init script) that gets attached to GitHub Releases.

## Code Style Requirements

- **Backend is source of truth.** No calculations, categorization, or color computation on the frontend.
- **No frontend-only models.** All TypeScript interfaces derive from the NSwag-generated client.
- **Always use remote functions**, never raw fetch/requests on the frontend. Use the remote functions attribute to automatically generate type-safe API calls with Zod validation.
- **Strings/messages live on the frontend** (translation layer).
- **UI copy is Simplified Technical English (ASD-STE100), in American English.** Follow the
  `simple-english` skill. `cd src/Web && pnpm run lint:copy` runs the Vale rules in
  `.vale/styles/Nocturne` over every extracted string. CI fails on errors.
- **No raw `double`-to-`decimal` casts and no `Math.Round(double, digits)`.** .NET 11 changed both
  (`(decimal)1.2` is `1.1999999999999999555910790150`; `Math.Round(0.175, 2)` is `0.17`). Convert
  with `DecimalConversion.ToDecimal()`, round with `ScaledRounding.Round`, and declare a decimal
  factor as a decimal constant (`GlucoseConstants.MgdlPerMmolDecimal`): the compiler folds a cast
  of a `const double` to the same wrong number. Both helpers are in `Nocturne.Core.Models`.
- **No emoji.** Use Lucide icons for UI elements.
- **Comments carry only what the code cannot.** No narration, no benefit tails, no change history,
  no step-by-step banners. Rationale lives at one site and is referenced elsewhere with
  `<see cref="..."/>`. See the Comments section in `AGENTS.md`.
