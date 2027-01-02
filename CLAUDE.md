# CLAUDE.md

Nocturne is a .NET 11 rewrite of the Nightscout diabetes management API. v1, v2 and v3 match the legacy
JavaScript API 1:1; v4 is new. `AGENTS.md` says where code and types belong, how to test on a shared machine
and how to write a comment.

## Commands

```bash
scripts/setup.sh                   # toolchain and first build of a new Linux machine; seconds when ready
                                   # cloud sessions and the devcontainer start it by themselves
aspire start                       # the whole stack; in a worktree: aspire run --isolated
aspire describe                    # URLs; also: aspire logs nocturne-api
aspire resource nocturne-api restart   # after a new migration; other API edits hot-reload
                                   # a change under src/Aspire needs an Aspire restart
dotnet build                       # also generates the web API client, which a fresh clone lacks
dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true  # force that client
(cd crates && cargo build --release -p nocturne-alerts-ffi)                        # after a change in crates/
GenerateNSwagClient=false dotnet ef migrations add <Name> -p src/Infrastructure/Nocturne.Infrastructure.Data.Migrations -s src/API/Nocturne.API
scripts/test-gate.sh dotnet tests/Unit/Nocturne.API.Tests "FullyQualifiedName~EntryServiceTests"
scripts/test-gate.sh web-changed
scripts/test-gate.sh guards        # before every push; --help lists every mode
(cd src/Web/packages/app && pnpm run check)
(cd src/Web && pnpm --recursive --no-bail run lint:ci && pnpm run lint:copy)
```

Run tests only through the gate, and only those near your change. `e2e/` runs in CI only (`tests/README.md`).

## Rules

- Tests: xUnit, FluentAssertions, Moq. Test projects mirror the source; an integration test carries
  `[Trait("Category", "Integration")]`.
- Web: SvelteKit 2, Svelte 5 runes, Tailwind CSS 4, shadcn-svelte, layerchart, Zod 4.
- The backend is the source of truth: the frontend calculates, categorizes and colors nothing, and every
  model there comes from the generated client.
- The frontend calls the API through generated remote functions, never raw requests (`remote-functions` skill).
- Strings live in the frontend, in Simplified Technical English with American spelling (`simple-english` skill).
- Unix milliseconds (`Mills`) are the truth of a time; dates are computed from them.
- Never cast a `double` to `decimal` or call `Math.Round(double, digits)`: .NET 11 changed both.
- No emoji; use Lucide icons. Never edit generated files. Never commit a plan or a design document.
- A comment carries only what the code cannot, at one place.

## Read the comment before you change

A rule stands once, in the comment on the code it is about. When you add one, write it there and point to it here.

- Worktrees, ports: `src/Aspire/Nocturne.Aspire.Host/WorktreeDetection.cs` (`WorktreeDetection`)
- Dev seed, auto-login: `src/Aspire/Nocturne.Aspire.Host/DevOptions.cs` (`DevOptions`)
- Client generation: `src/API/Nocturne.API/Nocturne.API.csproj` (`GenerateNSwagClient`)
- `deploy/` (generated): `scripts/publish-release.cs`, `src/Aspire/Nocturne.Aspire.Host/Publishing/PublishedStack.cs` (`PublishedStack`)
- Translations: `src/Web/wuchale.shared.js`; vendored water-ui: `src/Web/pnpm-workspace.yaml` (`water-ui`)
- Decimals: `src/Core/Nocturne.Core.Models/DecimalConversion.cs` (`DecimalConversion`), `src/Core/Nocturne.Core.Models/ScaledRounding.cs` (`ScaledRounding`)
- Sign-in, sessions: `src/API/Nocturne.API/Services/Auth/SignInCompletion.cs` (`SignInCompletion`), `src/API/Nocturne.API/Services/Auth/PasskeyEnrolment.cs` (`PasskeyEnrolment`)
- What a connector may read as a refused sign-in, a new sign-in setting or listener: `src/Connectors/Nocturne.Connectors.Core/Services/ConnectorSignInHold.cs` (`ConnectorSignInHold`)
- What a pull leaves as it is when a switch of its connector is off: `src/Connectors/Nocturne.Connectors.Core/Services/SwitchedOffRecords.cs` (`SwitchedOffRecords`)
- Giving access, minting a credential: `src/API/Nocturne.API/Extensions/HttpContextExtensions.cs` (`CallerGrantCeiling`)
- Opening a database context: `src/Infrastructure/Nocturne.Infrastructure.Data/Services/NocturneDbContextFactory.cs` (`INocturneDbContextFactory`)
- An edit that reads a document, changes some of its fields and writes it back whole: `src/Infrastructure/Nocturne.Infrastructure.Data/RowsAsRead.cs` (`RowsAsRead`)
- A field of a v4 record that a form edits: `src/API/Nocturne.API/Models/Requests/V4/IStatesUnchanged.cs` (`IStatesUnchanged`)
- Writes that must commit together: `src/Infrastructure/Nocturne.Infrastructure.Data/DbUnitOfWork.cs` (`DbUnitOfWork`)
- Opening a DI scope, work outside a request or for other tenants: `src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantJobScope.cs` (`TenantJobScope`)
- What a share or clamp setting means: `src/Core/Nocturne.Core.Contracts/Multitenancy/ICategoryReadContext.cs` (`ICategoryReadContext`)
- A legacy write that stores an uploaded document, a credential in it: `src/Core/Nocturne.Core.Models/UploadedCredentials.cs` (`UploadedCredentials`)
- What a log call may pass, a new log sink: `src/Aspire/Nocturne.Aspire.ServiceDefaults/LogRecordCleaning.cs` (`LogRecordCleaner`)
- SignalR hubs: `src/API/Nocturne.API/Hubs/TenantHubFilter.cs` (`TenantHubFilter`)
- PostgreSQL roles: `src/Aspire/Nocturne.Aspire.Hosting/NocturneDatabaseExtensions.cs` (`NocturneDatabaseExtensions`)
- Session settings, pool: `src/Infrastructure/Nocturne.Infrastructure.Data/Interceptors/TenantConnectionInterceptor.cs` (`TenantConnectionInterceptor`)
- A new tenant table, what a share or clamped member reads: `src/Core/Nocturne.Core.Models/Authorization/ShareDataCategories.cs` (`ShareDataCategories`), `src/Infrastructure/Nocturne.Infrastructure.Data/Security/ShareRlsPolicy.cs` (`ShareRlsPolicy`), `src/Infrastructure/Nocturne.Infrastructure.Data/Security/ShareFields.cs` (`ShareFields`)
- A value calculated from doses or meals, for a reader the 24-hour clamp limits: `src/Core/Nocturne.Core.Clinical/LoopAnalysis/VisibleHistory.cs` (`VisibleHistory`)
- Reaching rows the 24-hour clamp hides: `src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/HistoryClampLiftExtensions.cs` (`HistoryClampLiftExtensions`)
- Writing a tenant row, a grant or a membership that a cache holds a copy of: `src/Infrastructure/Nocturne.Infrastructure.Data/DbUnitOfWork.cs` (`EvictAtEnd`), `src/API/Nocturne.API/Multitenancy/TenantRowWrites.cs` (`TenantRowWrites`)
- Caching tenant data: `src/API/Nocturne.API/Services/Caching/ITenantCache.cs` (`ITenantCache`); HTTP caching: `tests/Unit/Nocturne.API.Tests/Controllers/ResponseCachePolicyTests.cs` (`ResponseCachePolicyTests`)
- Database work at startup: `src/API/Nocturne.API/Services/Database/DatabaseStartup.cs` (`DatabaseStartup`)
- A new record table: `src/Infrastructure/Nocturne.Infrastructure.Data/Entities/IWriterStamped.cs` (`IWriterStamped`)
- Writing onto a stored dose, carb intake, BG check, device event, note, glucose or health reading, calibration, bolus calculation or night of sleep, or a new column of one: `src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/PersonEdits.cs` (`PersonEdits`)
- A migration: `src/Infrastructure/Nocturne.Infrastructure.Data/MigrationOverlapAttributes.cs` (`OverlapSafeAttribute`)
- A migration, scheduled job or startup pass that writes records: `src/Infrastructure/Nocturne.Infrastructure.Data/WriteBackEffectAttribute.cs` (`WriteBackEffectAttribute`)
- An index or key on an existing table: `src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/ConcurrentIndexBuilder.cs` (`ConcurrentIndexBuilder`), `tests/Unit/Nocturne.Infrastructure.Data.Tests/Migrations/UniqueIndexDeduplicationGuardTests.cs` (`UniqueIndexDeduplicationGuardTests`)
- A migration that reads or writes tenant rows: `tests/Unit/Nocturne.Infrastructure.Data.Tests/Migrations/DataMigrationTenantContextGuardTests.cs` (`DataMigrationTenantContextGuardTests`)
- The migration baseline: `scripts/squash-migrations.cs`
- Filtering by a long id list: `src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/ArrayFilterPlans.cs` (`ArrayFilterPlans`)
