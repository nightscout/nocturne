# Nocturne tests

| Suite | Where | Runs with | CI job |
|---|---|---|---|
| .NET unit | `tests/Unit/*` | xUnit, SQLite in memory | `unit`, three runners (`Nocturne.API.Tests` on two by its `CiRunner` trait, the rest) |
| .NET integration, database | `tests/Integration/Nocturne.Infrastructure.Data.Tests`, `Nocturne.Connectors.Tests`, `Category=Integration` in `tests/Unit/Nocturne.API.Tests` | xUnit, one shared Postgres container | `integration-db`, two runners (the integration projects, the unit projects) |
| .NET integration, API | `tests/Integration/Nocturne.API.Tests` | the API in-process on a real port, shared Postgres; Nightscout + MongoDB containers for parity and migration | `integration-api`, four runners (`CiRunner` trait) |
| Alert engine parity | `tests/Parity`, `tests/Unit/Nocturne.Alerts.Native.Tests` | golden corpus, Rust FFI | `alert-corpus-check`, `alerts-ffi-parity` |
| Web unit | `src/Web/packages/{app,bot,bridge,cms,portal}` | vitest (node) | `web-app-unit`, `web-static` |
| Web components | `src/Web/packages/app/**/*.svelte.test.ts` | vitest browser mode, headless chromium | `web-app-browser`, four shards (`--shard`) |
| Web server render | `src/Web/packages/app/**/*.render.test.ts` | vitest | `web-static` |
| End to end | `e2e/` | docker compose on the production images, vitest (API) + Playwright (web) | `e2e` |
| Migration upgrade | `e2e/scripts/migration-upgrade.ts` | the latest release, then this checkout, on one database | `migration-upgrade` |
| Migration overlap | `e2e/scripts/migration-overlap.ts` | the previous build of main serving while this checkout migrates its database | `migration-overlap` |
| Benchmarks | `tests/Performance` | BenchmarkDotNet, manual | none |

No test starts Aspire. Docker is required for everything but the unit suites.

## Running

Locally, run tests through `scripts/test-gate.sh`, and only the tests near your change; the full
suites and e2e run in CI. `AGENTS.md` ("Running tests locally") has the commands. The gate takes
turns with every other run on the machine (`HEAVY_SLOTS` machine-wide slots, the owner format and
dead-holder rules at the top of its slot functions) and shares one Postgres container,
`nocturne-test-pg`, between them.

That container reaches `SharedPostgres` as `NOCTURNE_TEST_PG`, a superuser connection string: with
it set, a test process starts no container and keeps to databases named `ntr_<run>_…` on that
server, which it drops on exit (and the next process drops those of a run that died). A test
process that loses its hold on the server (a restart, or the machine asleep) fails its next
fixture rather than run on. Any PostgreSQL 17 server kept for tests will do, since `SharedPostgres`
resets the passwords of the `nocturne_*` roles on it. A database name a fixture asks for may take
50 bytes, so that the 13 bytes of a shared server's prefix keep it within PostgreSQL's 63, in CI too.

What CI and the gate run underneath (these start one Postgres container per test process unless
`NOCTURNE_TEST_PG` is set):

```bash
# .NET unit tests (name a project on Linux/macOS: the solution carries Windows-only projects)
dotnet test tests/Unit/Nocturne.API.Tests --filter "Category!=Integration"

# .NET integration tests
dotnet test tests/Integration/Nocturne.Infrastructure.Data.Tests
dotnet test tests/Integration/Nocturne.API.Tests
dotnet test tests/Unit/Nocturne.API.Tests --filter "Category=Integration"

# Web (from src/Web; the app suites need the generated API client, i.e. one API build).
# test:unit first builds @nocturne/bridge and @nocturne/bot, which the node suite imports.
pnpm --filter @nocturne/app run test:unit --run
pnpm --filter @nocturne/app exec vitest --config vitest.browser.config.ts --run
pnpm --filter @nocturne/bot run test

# End to end (from e2e/; CI only for agents)
pnpm install
pnpm e2e            # build the images whose inputs changed, start, run everything, stop
pnpm e2e:api        # the same, API specs only
pnpm e2e:web        # the same, web specs only
pnpm e2e:up         # start and leave running: prints the tenant URL, a token, the DB URL
pnpm e2e:down
pnpm e2e:upgrade    # migration upgrade test
pnpm e2e:overlap    # migration overlap test
```

`dotnet test` accepts a directory only when it holds exactly one project or solution file, and a
bare `dotnet test` resolves `nocturne.sln`, which carries the Windows-only Desktop and Widget
projects; on Linux and macOS, name a project.

## End to end (`e2e/`)

`e2e/` is its own pnpm package with its own lockfile. It cannot join the `src/Web` workspace:
`Dockerfile.web` installs that workspace's lockfile with `--frozen-lockfile --offline` and a
build context holding only `src/Web/packages`, so a member outside it breaks the image build.

`docker-compose.yml` runs:

| Service | Image | Limits | Notes |
|---|---|---|---|
| `postgres` | `postgres:17.12-alpine` | 1 GB, 1 CPU | the production role bootstrap (`docs/postgres/container-init/00-init.sh`); tmpfs data directory, fsync, synchronous commit and full-page writes off |
| `mocks` | `node:24-alpine` + `e2e/mocks` | 96 MB | fake third-party vendors |
| `api` | `nocturne-api:e2e` | 512 MB, 2 CPUs | the SDK container build, as released; `NOCTURNE_ENABLE_DEV_ONLY_ENDPOINTS=true` |
| `web` | `nocturne-web:e2e` | 320 MB, 1 CPU | `Dockerfile.web`, as released |

Ports: API 1630, web 1631, Postgres 1633, mocks 1634 (`E2E_*_PORT` overrides them). Tenants are
reached as `http://<slug>.nocturne.localhost:1631`: `*.localhost` resolves to loopback in
browsers, the web server proxies `/api` to the API as it does behind the gateway, and specs that
call the API directly send the tenant host as `X-Forwarded-Host`. There is no gateway container.

`scripts/stack.ts build` tags each image with a hash of its inputs (the committed tree plus any
uncommitted change under `src/`, or under `src/Web` and the generated client for the web image)
and rebuilds only when that hash has no image. CI passes `E2E_BUILDX_CACHE=type=gha,...` for a
buildx layer cache. `E2E_SKIP_BUILD=1` uses whatever `:e2e` images exist; `E2E_KEEP_STACK=1`
leaves the stack running after `pnpm e2e`. On failure the compose logs are written to
`e2e/docker-compose-logs.txt` and every container's exit state is printed (with the logs too when
the stack never came up). A crash in the API writes a minidump and a JSON crash report with every
thread's stack to `e2e/crash-dumps/`, which CI uploads with the logs. Playwright keeps traces,
screenshots and video for failed tests only.

**The dev-only endpoints.** Specs seed tenants, add members to them and mint sessions
through `/api/v4/dev-only/admin/seed-tenant`, `/api/v4/dev-only/admin/tenants/{id}/members` and
`/api/v4/dev-only/auth/login`. They exist in
Development, or when `NOCTURNE_ENABLE_DEV_ONLY_ENDPOINTS` is exactly `true`
(`DevOnlyEndpoints`); the API logs a warning at startup when it is. `DevOnlyEndpointsTests`
asserts the default is off and that no appsettings file, compose bundle, Portainer stack or Helm
chart sets it.

**Specs.** `src/helpers/tenant.ts` seeds an isolated tenant with a random slug, so spec files and
Playwright tests run in parallel; it returns an owner-authenticated client, an anonymous one, and
the browser login link. `src/helpers/signalr.ts` speaks the SignalR JSON protocol over the
runtime's WebSocket for realtime specs. `src/helpers/http.ts` is a thin typed fetch client (the generated NSwag
client lives inside the SvelteKit app and is gitignored). `src/helpers/data.ts` builds CGM series
and treatments.

**Passkeys.** `src/helpers/virtual-authenticator.ts` exports a `test` whose page holds a Chromium
virtual authenticator until the test ends. The authenticator belongs to that page, so a spec
registers and signs in on the same one. `src/web/passkey-registration.e2e-spec.ts` completes the
passkey flows that can run beside other specs: adding a passkey, a member invite, a site creation
link and an access request. First-run setup exists once per instance, so
`src/setup/first-run-setup.e2e-spec.ts` runs alone (`playwright.setup.config.ts`), before the other
suites of `pnpm e2e` and `pnpm e2e:web`, and deletes its site after each attempt, which opens setup
again. The account it made stays, with its passkey and its platform administrator right, so the suites
that follow start with one administrator who belongs to no site. By hand, `pnpm test:setup` needs a
stack with no sites, which one from `pnpm e2e:up` is not.

**Fake vendors.** `e2e/mocks/server.ts` serves each vendor under a path prefix; a connector is
pointed at `http://mocks:8080/<vendor>`. Every vendor also answers `GET /<vendor>/__requests`
with the requests it served (and `DELETE` to clear them), for asserting what a connector called.
Nightscout (`vendors/nightscout.ts`) serves 48 hours of generated five-minute readings and a few
treatments anchored to the request time, and honours the connector's `count` and date queries.
`vendors/nightscout-migration.ts` is a Nightscout with a fixed history for the migration job: more
entries and treatments than one migration page, `created_at` strings with and without an offset,
and Nightscout's newest-first `created_at` ordering and filters. The job migrates from its sub-path
`http://mocks:8080/nightscout-migration`, with and without a trailing slash, so a Nightscout hosted
under a path is covered.
To add a vendor, write a module exporting a `Vendor` and list it in `server.ts`.

Google Health (`vendors/google-health.ts`) validates authorization-code PKCE, client credentials,
redirect URIs and one-use codes, serves account identity, refresh/revocation and two pages of
steps, heart rate, weight and sleep. The stack configures one instance client
(configured by global setup through the platform-admin settings API) whose redirect URI is the apex of the TLS proxy, so every
tenant shares it; each consent picks a fake Google account named after the tenant
(`mock_account`), which keeps tenants' data apart. The browser spec intercepts only Google's
external consent navigation; the apex callback, its relay to the tenant host, the web callback,
API, encrypted credential store, worker and PostgreSQL handle the rest. API specs reject incorrect/replayed state and preserve a user-deleted sleep session on
repeat import. A delayed-vendor browser regression disconnects during inventory scanning,
reloads while revocation is pending, and verifies one request stops the scan, preserves imported
records and completes local disconnection despite a slow Google revocation response. Opening
or reloading the settings page must not automatically scan inventory.
These tests do not verify Google's real consent policy or API availability.
Only `e2e/docker-compose.yml` sets `NOCTURNE_GOOGLE_HEALTH_MOCK=true`; the fixed fake-vendor
transport also requires dev-only endpoints to be enabled. Production defaults keep Google's
HTTPS destinations unchanged.
The Google browser spec uses the test-only Caddy TLS proxy on port 1635 (`E2E_WEB_TLS_PORT`),
with Chromium accepting its internal CA. It serves the apex as well as tenant hosts, so the
HTTPS redirect URI and the relay to the tenant host run as they do in production. The setup and
creation-link specs use it too, since the setup wizard refuses plain HTTP. Other browser specs
retain their HTTP origin. The upgrade stack uses port 1645.

**Migration upgrade.** `pnpm e2e:upgrade` starts the latest release
(`ghcr.io/nightscout/nocturne/nocturne-api:latest`; override with `E2E_PREVIOUS_API_IMAGE`) on a
fresh database, seeds three tenants (sample data, uploads, lab results, share links, a connector
with a secret, an API token), swaps the API container for the image built from the checkout on
the same database, and requires it to become healthy and read every tenant back unchanged, both
through the old API token and through a new session. Features the previous release lacks are
skipped there and left out of the comparison. It runs on its own ports beside `pnpm e2e:up`. On
the way it starts the checkout with `PostgreSql__StartupMigrations=Verify` on the unmigrated
database, which must refuse to start, and runs `migrate` after the upgrade, which must find
nothing left.

**Migration overlap.** `pnpm e2e:overlap` starts the previous build of main
(`ghcr.io/nightscout/nocturne/nocturne-api:develop`; override with
`E2E_OVERLAP_PREVIOUS_API_IMAGE`) on a fresh database, seeds two tenants, and asks the checkout's
`migration-plan` what it would apply. With nothing pending it stops there. Otherwise it runs the
checkout's `migrate` while the previous image keeps serving, with a write and two reads through it
every half second before, during and after the step. It then diffs the catalog (a table or column
gone, a changed type, a column made `NOT NULL`, a new required column without a default on an
existing table) and reads every tenant back through the previous image. Last, the checkout starts
with `Verify` and reads every tenant back. A finding fails the run only when the plan declared every
pending migration overlap-safe; otherwise it is printed. It runs on ports 1650 to 1655.

## Integration test infrastructure

**`SharedPostgres`** (`tests/Shared/Nocturne.Tests.Shared/Infrastructure`) starts one
`postgres:17.12` container per test process with the production role bootstrap, durability off on
tmpfs. It migrates a template database once (with the share-RLS and storage-parameter
reconcilers the API runs at startup) and hands each fixture a `CREATE DATABASE … TEMPLATE` clone,
reachable as `nocturne_migrator`, `nocturne_app` or the bootstrap superuser.
`CreateEmptyDatabaseAsync` clones the bootstrapped, unmigrated database for tests that walk the
migration chain themselves. A migration test that seeds part-way along the chain asks
`CreateDatabaseAtMigrationAsync(migration, prefix)` for a database migrated up to that migration:
it clones the nearest checkpoint at or below it and migrates the rest (at most 24 migrations). The
checkpoints are template databases every 25 migrations, each built once per process on first use by
cloning the one before it and migrating forward; the fully migrated template is built apart from
them. A migration name not in the chain throws. The chain starts at the squashed baseline (see
`scripts/squash-migrations.cs`), so a test can seed no earlier than it.

**`ApiIntegrationTestFixture`** runs the API with `WebApplicationFactory` on a real Kestrel port
(so HttpClient and SignalR connect over sockets) as Development, against its own `SharedPostgres`
database, with `BASE_DOMAIN=localhost:{port}`. It seeds one tenant through the dev-only seed
endpoint, and its clients address that tenant's host (`integration.localhost:{port}`; SignalR sends
it as `X-Forwarded-Host`), each presenting a client address of its own signed with the instance key,
so the per-client rate limits see one client per test rather than the whole suite on loopback.
Between tests it truncates the record and credential tables, removes every other tenant, restores
the seeded tenant (active, owner with a passkey) and re-seeds the `api-secret` grant. The parity
fixture seeds its own tenant the same way, with Nightscout's `API_SECRET` as a legacy-secret grant. Use `ApiFactory` for any `WebApplicationFactory`
over the API: the API's entry point also carries NSwag's static `CreateHostBuilder`, which
`WebApplicationFactory` otherwise prefers, and that host has no endpoints.

**API integration shards.** The classes deriving `ApiIntegrationTestBase` are split across fourteen
xUnit collections, `ApiIntegrationShards.One` to `Fourteen` (`Infrastructure/IntegrationTestCollection.cs`).
Each has its own `ApiIntegrationTestFixture`, so its own API host on its own port and its own
database. The shards run in parallel; the tests inside one run one after another. A class names its
shard on itself, `[Collection(ApiIntegrationShards.Two)]`; the remarks on `ApiIntegrationShards`
give the rules and `ApiIntegrationShardTests` holds them. The shards are balanced by measured
duration, so put a new class in the shortest. To find it or to rebalance, take the
`integration-api-trx-<runner>` artifacts of a CI run (kept on success too), or run the suite with
`--logger "trx;LogFileName=api.trx"`. Within a shard the classes run one after another, so order a
shard's results by start time and charge each class from the previous class's last test end to its
own last test end. That charge includes the cleanup before each test and the class's own fixtures,
such as the MongoDB container of the migration classes. Total the classes of each shard.

**CI runners.** CI runs the suite on four runners, the `integration-api` matrix. Every test carries
a `CiRunner` trait that `CiRunnerTestFramework` (`tests/Shared`) reads off its collection, and each
runner runs `--filter "CiRunner=<runner>"`. `CiRunners` (`Infrastructure/CiRunners.cs`) places each
shard on a runner; a class in no shard runs on runner 1. `CiRunnerTests` holds that every shard has
a runner and that the matrix and the coverage job list every runner. A runner pays the containers,
the template migration and the hosts once, so balance the runners' totals as well as the shards; a
runner's job time is the measure, as a runner of many collections slows more than its shards' totals
say. A runner also takes at least as long as its longest class, which no placement shortens, so
split a class by subject before it sets the time of its runner: the write-back tests against a real
Nightscout are three classes on one base (`WriteBackNightscoutTestBase`), each run against two
releases. With up to five shards on four cores, `xunit.runner.json` allows six threads, so no shard
waits for another to end before it starts. To run one runner's share locally, use the same filter:

```bash
dotnet test tests/Integration/Nocturne.API.Tests --filter "CiRunner=2"
```

**Parity shards.** The parity classes are split the same way across `ParityShards.One` and `Two`
(`Infrastructure/ParityTestFixture.cs`), each with its own `ParityTestFixture`: a Nightscout 15.0.9
container, its MongoDB, and an API host on its own database. The same rules apply, held by
`ParityShardTests`, and they are balanced and measured the same way. Nightscout serves summary,
properties and `ddata` reads from memory that it reloads from Mongo when a write arrives (at once,
then a second after the last of a burst, at least every 5 seconds; constants in its source, with no
setting) and on its once-a-minute heartbeat. A test that reads that memory waits once, after its
last write, for a reload that started after the wait began to have finished (`ParityTestBase.WaitForNightscoutBodyAsync`, whose remarks say how it tells);
a test that compares Nightscout's in-memory data without writing calls `WaitForNightscoutEmptyAsync`
first.

**SQLite unit databases.** `TestDbContextFactory.CreateSqlite*` copies a schema built once per
process into each test's in-memory database with SQLite's backup API instead of running
`EnsureCreated` per test.

## Quarantine

`tests/quarantine.txt` lists the tests that fail on a known product bug, one line each: the test's
fully qualified name and the bug. It is the only such list. `tests/quarantine.sh exclude` turns it
into the `dotnet test --filter` that CI's blocking `integration-api` runners add to their own, and
`tests/quarantine.sh include` into the filter of the non-blocking `integration-api-quarantine` job,
which runs only the quarantined tests so they stay visible without failing the run (`tests-passed`
does not need it):

```bash
dotnet test tests/Integration/Nocturne.API.Tests --filter "$(tests/quarantine.sh exclude)"
dotnet test tests/Integration/Nocturne.API.Tests --filter "$(tests/quarantine.sh include)"
```

A quarantined test is never edited to pass. The fix for its bug removes its line, in the same
change. A test is quarantined for a product bug, never for a stale expectation: that is fixed in the
test.

## Parity divergences

The parity tests compare each request with Nightscout 15.0.9. Where Nocturne answers differently on
purpose, `Parity/ParityDivergences.cs` lists the test and request with the reason, and
`ParityTestBase` asserts the status and JSON body kind Nocturne answers with instead of comparing.
The kinds of difference allowed there are listed in the remarks of `ParityDivergences`.
A difference that is a Nocturne bug is quarantined instead.

## Coverage

CI collects Cobertura coverage from the .NET jobs (`unit`, `integration-db` and `integration-api`;
`--settings tests/coverage.runsettings --collect "XPlat Code Coverage"`, which excludes test
assemblies, migrations and generated code). Each `integration-api` runner uploads its own report,
`coverage-dotnet-integration-api-<runner>`, and the coverage job merges every `coverage-*` artifact.
The quarantined run collects none.
CI also collects coverage from the web vitest suites (`--coverage`, the v8 provider). The app's
suites (`web-app-unit` and the `web-app-browser` shards) collect it only on pushes to main and
manual runs (`APP_COVERAGE`), for the trend. An app figure from the node suite alone would
understate it, so a pull request's report and gate leave the app out, and its patch line counts the
changed app source lines as not measured. Each shard uploads its raw istanbul coverage, and the
`coverage` job merges it with `src/Web/packages/app/tools/merge-coverage.mjs` before writing
Cobertura, so a branch whose arms different shards hit counts as one run would count it. A shard
writes its report even when a test fails; when a shard's report is still missing, the app is
reported as incomplete (`null` in main's baseline), not as a lower figure. The app's coverage
globs live in `src/Web/packages/app/coverage-sources.js`, shared by both vitest configs and the
report's count of a pull request's unmeasured app lines. The
`coverage` job merges the .NET reports with ReportGenerator and runs
`.github/scripts/coverage-report.mjs`, which writes line and branch coverage per area (API,
Infrastructure, Core, Connectors, Services, app, bot, portal, bridge, cms), the change against
the nearest earlier baseline main uploaded, and the coverage of the lines the pull request adds. The report goes to the job summary and to one comment on the pull
request that is updated by every run. The `coverage` job posts it for a pull request from this
repository. A fork's pull request runs with a read-only token, so `coverage-comment.yml` posts it
instead, on `workflow_run` with a write token; it never checks out the pull request and only
comments where the pull request's head is the tested commit. Generated code (the API client,
EF migrations) is excluded from coverage.

The gate: the job fails when patch coverage is below `COVERAGE_PATCH_THRESHOLD` (a repository
variable, default 60%). Nothing else about coverage fails a build.

Locally:

```bash
dotnet test tests/Unit/Nocturne.API.Tests --filter "Category!=Integration" \
  --settings tests/coverage.runsettings --collect "XPlat Code Coverage" --results-directory TestResults/unit
dotnet tool install --global dotnet-reportgenerator-globaltool
reportgenerator "-reports:TestResults/**/coverage.cobertura.xml" -targetdir:coverage-merged -reporttypes:Cobertura
(cd src/Web && pnpm --filter @nocturne/app exec vitest --config vitest.config.ts --run --coverage)
node .github/scripts/coverage-report.mjs --base origin/main \
  --reports 'coverage-merged/Cobertura.xml,src/Web/packages/*/coverage/**/cobertura-coverage.xml'
```

## Parallelism

- .NET: `dotnet test` over a solution builds and runs the test assemblies in parallel (MSBuild
  nodes); xUnit runs collections in parallel on one thread per core, which measured faster than a
  lower cap for the same memory. Integration fixtures each get their own cloned database, so their
  collections run in parallel too, the API integration and parity shards of a CI runner among
  them. The unit `Nocturne.API.Tests` starts its slowest classes first (`TestSuite/SlowestClassesFirst.cs`),
  so none of them runs alone at the end of the run; list a class there when it grows past about
  40 s in the unit TRX. CI runs that suite on two runners. A class lands on one by itself
  (`TestSuite/CiRunners.cs`); the list also places its slow classes, so to rebalance, total the test
  durations of each `unit-trx-api-<runner>` artifact and move a listed class to the other runner.
- vitest: the app unit suite uses half the cores, between two and four; the browser suite two pages,
  always headless; the other packages run their default pool.
- e2e: vitest and Playwright use half the cores, at least two (`E2E_API_WORKERS`,
  `E2E_WEB_WORKERS`); every test seeds its own tenant.

## CI

`.github/workflows/tests.yml` starts with a `changes` job (`dorny/paths-filter`) that skips jobs a
pull request does not touch; manual runs test everything, and so do pushes to main that did not come
through the merge queue. Require
`tests-passed`: it is green when every job it depends on passed or was skipped.

On main a run that has started always finishes, and a newer push replaces the run that waits. In a
burst of merges some main commits therefore get no run. A pull request's coverage is compared with
the nearest earlier main commit that has a report, and the report names it.

`tests.yml`, `video.yml`, which bundles the films, and `codeql.yml`, which scans the code, run only
their `changes` job on a draft. `gh pr ready` starts the rest, and from then on every push starts
them again. Before a merge, wait for six checks by name: `tests-passed`, `video-build (report)`,
`video-build (feature)`, `CodeQL (actions)`, `CodeQL (csharp)` and `CodeQL (javascript-typescript)`.
`tests-passed` does not include the other five. A commit pushed to a draft has none of the six, so a
green run or "no check failed" does not mean that it was tested.

Going back to draft cancels the three and turns `tests-passed` red. The next `gh pr ready` starts
new runs, and the red check stays until the new one replaces it at the end of the run. When a ready
pull request has no run in progress and one of the six is red from the draft or missing, go back to draft and make it
ready again. That can happen to a pull request from a fork, and after a merge conflict. Do the same
after you change the base branch by hand: no run starts by itself, and the old checks did not see
the new difference. Do not run the red `tests-passed` of a draft again: it stays red, and it cancels
the run that would replace it.

Auto-merge waits only for the checks a ruleset for main requires; without one it merges at once.
With it, `gh pr merge <number> --auto --squash --match-head-commit <sha>` merges when they are
green. The head is compared only when the command runs: when someone with write access pushes later,
auto-merge stays on and merges the new commit once its own checks are green. A Claude cloud session
cannot turn it on, since GitHub has it only in GraphQL. There, `gh api -X PUT
repos/nightscout/nocturne/pulls/<number>/merge -f merge_method=squash -f sha=<sha>` merges at once,
and GitHub answers 405 until the required checks are green.

Two workflows change main without a pull request, and both change translations only:
`sync-translations.yml` and `translator-merge.yml`. They write each required check on their own
commit as a status that says it was not tested (`.github/scripts/land-commit.cjs`). Once a check is
required, GitHub refuses every other direct push to main of a commit without it.

The workflows are ready for a merge queue, which is on once a ruleset for main requires it
(Settings, Rules); until then `gh pr merge` merges at once. The queue tests each pull request again
on top of main and the pull requests ahead of it (`merge_group`), with the same path filter, and
moves main to the commit it tested. `CodeQL (...)` reports success in a merge group without a scan;
main is scanned after the merge. Main's own run then leaves out the jobs the queue passed on that
commit, except those that leave a cache or a coverage report behind
(`.github/scripts/queue-passed.sh`). A direct push gets the full run. With the queue on, `gh pr
merge` only adds a pull request to it: it is merged when `gh pr view` says `MERGED`. A change to
`src/Web/vendor/water-ui` needs a merge commit, which the queue does not make: an administrator
merges it with `gh pr merge --merge --admin`.

`build` compiles every test project once and runs the API client codegen; `unit`, `integration-db`,
`integration-api`, `alert-corpus-check` and `alerts-ffi-parity` run its assemblies with
`--no-build`, and `web-static` (typechecks, lint, the node suites), `web-app-unit` and
`web-app-browser` read its generated client. `sdk-tolerant-models` (Java), `sdk-kotlin` and `sdk-rust` generate
an SDK from its OpenAPI document and build it, so a spec a generator cannot build fails the pull
request instead of `sdk-publish.yml` on a release tag. `images` builds the API and web images once and `e2e`,
`migration-upgrade`, `migration-overlap` and `home-assistant-image` (the Home Assistant app image, pull requests and merge groups only) load
them from artifacts. It runs beside `build` to keep the e2e path short, so it generates its
own client for the web image. The repeated setup lives in composite actions under
`.github/actions/`: .NET and the NuGet cache, Node and pnpm with the store cache, Playwright's
chromium shell, and unpacking the build's assemblies.

Container images are published by `docker-publish.yml`: `:develop` and `:main-<sha7>` on every
push to main, the version tag and `:latest` on a `v*` release tag (a pre-release tag does not move
`:latest`). Pull requests publish no images: `images` and `home-assistant-image` build them on the runner, and
`image-digests` builds the gateway and the demo service twice, at two commits, and fails when a digest differs.

## Adding tests

- Unit tests mirror the source tree: `tests/Unit/Nocturne.{Project}.Tests/`.
- `[Trait("Category", "Integration")]` marks a test that needs Docker; `TestCategoryTraitTests`
  requires it to bind to a fixture.
- Nightscout import (`src/API/Nocturne.API/Services/Migration`) is covered by
  `tests/Unit/Nocturne.API.Tests/Migration/` and `tests/Integration/Nocturne.API.Tests/Migration/`.
- Benchmarks: `dotnet run --project tests/Performance/Nocturne.API.Performance.Tests -c Release -- --list flat`.
