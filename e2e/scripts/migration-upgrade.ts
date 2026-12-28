// Upgrade test: the latest release writes a realistic database, then the API built from this
// checkout starts on that same database, has to apply its migrations and come up healthy, and
// must still read everything back. This is the path that crash-loops a self-hosted instance when
// a migration trips over data an older version wrote (see UniqueIndexDeduplicationGuardTests),
// which a fresh-database suite never exercises. On the way it checks the two ways an operator runs
// migrations as their own step: an instance with PostgreSql__StartupMigrations=Verify
// refuses the unmigrated database, and the `migrate` command, run again after the upgrade, has
// nothing left to change.
//
//   node scripts/migration-upgrade.ts
//
// E2E_PREVIOUS_API_IMAGE picks the starting image (default: the latest release, :latest).
// E2E_SKIP_BUILD=1 reuses an existing nocturne-api:e2e instead of building it.

import { clearCrashDumps, compose, composeRun, ensureImages, reportFailure, run } from "./lib.ts";
import { checkoutMigrations, type Seeded, upgradeStack } from "./upgrade-data.ts";

const PROJECT = "nocturne-e2e-upgrade";
const PREVIOUS = process.env.E2E_PREVIOUS_API_IMAGE ?? "ghcr.io/nightscout/nocturne/nocturne-api:latest";
// Its own ports, so it can run beside a live `pnpm e2e:up` stack.
const ports = { E2E_API_PORT: "1640", E2E_WEB_PORT: "1641", E2E_POSTGRES_PORT: "1643", E2E_MOCKS_PORT: "1644", E2E_WEB_TLS_PORT: "1645" };
const API = `http://127.0.0.1:${ports.E2E_API_PORT}`;
const BASE_DOMAIN = `nocturne.localhost:${ports.E2E_WEB_PORT}`;
const TENANTS = 3;
const { call, psql, host, snapshot, seedTenant, walkGlucoseStreams, assertSame } = upgradeStack(PROJECT, API, BASE_DOMAIN);

async function main() {
  const started = Date.now();
  const env = { ...ports, NOCTURNE_API_IMAGE: PREVIOUS, E2E_API_ENVIRONMENT: "Development" };

  if (process.env.E2E_SKIP_BUILD !== "1") await ensureImages({ only: "api" });
  if ((await run("docker", ["pull", "--quiet", PREVIOUS])) !== 0) {
    console.warn(`[upgrade] could not pull ${PREVIOUS}; using the local copy if there is one`);
  }

  await compose(PROJECT, ["down", "--volumes", "--remove-orphans", "--timeout", "5"], env);
  clearCrashDumps();
  try {
    // 1. The previous release on a fresh database. It predates NOCTURNE_ENABLE_DEV_ONLY_ENDPOINTS,
    // so it runs as Development, the only way it exposes the seed endpoints.
    console.log(`[upgrade] starting ${PREVIOUS}`);
    if ((await compose(PROJECT, ["up", "-d", "--wait", "--wait-timeout", "300", "api"], env)) !== 0) {
      throw new Error(`${PREVIOUS} did not become healthy on a fresh database`);
    }
    const migrationsBefore = Number(psql(`SELECT count(*) FROM "__EFMigrationsHistory"`));
    console.log(`[upgrade] previous release applied ${migrationsBefore} migrations; seeding ${TENANTS} tenants`);

    const tenants: Seeded[] = [];
    for (let i = 0; i < TENANTS; i++) {
      const t = await seedTenant(i);
      tenants.push({ ...t, expected: await snapshot(t.slug, { token: t.accessToken }) });
      console.log(`[upgrade]   ${t.slug}: ${tenants.at(-1)!.expected.entries.length} entries, ${tenants.at(-1)!.expected.treatments.length} treatments`);
    }

    const next = { ...env, NOCTURNE_API_IMAGE: "nocturne-api:e2e", E2E_API_ENVIRONMENT: "Production" };

    // 2. This checkout's API set to verify rather than apply refuses to start on a database that
    // lacks its migrations, and changes nothing. A refusal is an unhandled startup exception, so no
    // crash dump is wanted. The previous release may already hold them all (a release build).
    const applied = new Set(psql(`SELECT "MigrationId" FROM "__EFMigrationsHistory"`).split("\n"));
    const pending = checkoutMigrations().filter((id) => !applied.has(id));
    if (pending.length === 0) {
      console.log("[upgrade] the previous release holds every migration; skipping the Verify refusal");
    } else {
      console.log(`[upgrade] starting nocturne-api:e2e with PostgreSql__StartupMigrations=Verify (${pending.length} pending)`);
      const verify = await composeRun(PROJECT, "api", {
        options: ["-e", "PostgreSql__StartupMigrations=Verify", "-e", "DOTNET_DbgEnableMiniDump=0"],
      }, next, 180_000);
      if (verify.timedOut || verify.code === 0) {
        throw new Error(`with StartupMigrations=Verify the API ${verify.timedOut ? "kept running" : "exited 0"} on a database lacking ${pending.length} migrations`);
      }
      if (Number(psql(`SELECT count(*) FROM "__EFMigrationsHistory"`)) !== migrationsBefore) {
        throw new Error("an API with StartupMigrations=Verify applied migrations");
      }
    }

    // 3. Swap the API image in place; Postgres and its data directory stay up untouched.
    console.log("[upgrade] swapping to nocturne-api:e2e (this checkout)");
    const swapped = Date.now();
    const code = await compose(PROJECT, ["up", "-d", "--wait", "--wait-timeout", "300", "--no-deps", "api"], next);
    if (code !== 0) throw new Error("the API built from this checkout did not become healthy on the upgraded database");
    const migrationsAfter = Number(psql(`SELECT count(*) FROM "__EFMigrationsHistory"`));
    console.log(`[upgrade] healthy after ${Math.round((Date.now() - swapped) / 1000)}s; ${migrationsAfter - migrationsBefore} new migrations applied (${migrationsAfter} total)`);
    if (migrationsAfter < migrationsBefore) throw new Error("migration history shrank across the upgrade");

    // 4. Everything written by the previous release reads back the same, through a credential
    // it issued (the api-secret survives) and through a session the new API issues.
    for (const t of tenants) {
      await walkGlucoseStreams(t.slug);
      assertSame(await snapshot(t.slug, { secret: t.apiToken }), t.expected, `${t.slug} (api-secret)`);
      const login = await call<{ accessToken: string }>("POST", "/api/v4/dev-only/auth/login", { host: host(t.slug), body: { tenant: t.slug } });
      assertSame(await snapshot(t.slug, { token: login.accessToken }), t.expected, `${t.slug} (new session)`);
    }
    // 5. The migrate step, run again beside the serving API, has nothing left to apply.
    const migrate = await composeRun(PROJECT, "api", { command: ["migrate"] }, next, 300_000);
    if (migrate.timedOut || migrate.code !== 0) {
      throw new Error(`\`migrate\` on the upgraded database ${migrate.timedOut ? "did not finish" : `exited ${migrate.code}`}`);
    }
    if (Number(psql(`SELECT count(*) FROM "__EFMigrationsHistory"`)) !== migrationsAfter) {
      throw new Error("`migrate` applied migrations the upgrade had already applied");
    }
    console.log(`[upgrade] all ${TENANTS} tenants read back unchanged; \`migrate\` found nothing left; total ${Math.round((Date.now() - started) / 1000)}s`);
  } catch (err) {
    reportFailure(PROJECT, { printLogs: false });
    throw err;
  } finally {
    if (process.env.E2E_KEEP_STACK !== "1") await compose(PROJECT, ["down", "--volumes", "--remove-orphans", "--timeout", "5"], env);
  }
}

main().catch((err) => {
  console.error(`[upgrade] FAILED: ${err instanceof Error ? err.message : err}`);
  process.exit(1);
});

