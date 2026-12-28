// Overlap test: the previous build of main (the :develop image) writes a realistic database and keeps
// serving while this checkout's `migrate` runs beside it, as an update without a gap does. Then:
//
//   - the previous image's reads and writes during and after the step must not fail,
//   - no column or table it could map may be gone, change type, or become required, and no table it
//     writes may gain a required column without a default (a catalog diff, so every table counts,
//     not only those the reads below reach),
//   - everything it wrote must still read back through it, and through this checkout started with
//     PostgreSql__StartupMigrations=Verify.
//
// `migration-plan` says first whether the pending migrations are declared overlap-safe. Only then
// does a finding fail the run: a declared-unsafe update stops the old version before migrating, so
// its findings are reported and expected. Nothing pending means nothing to check.
//
//   node scripts/migration-overlap.ts
//
// E2E_OVERLAP_PREVIOUS_API_IMAGE picks the previous image (default: :develop, the last build of main);
// the workflow's manual run takes it as an input, so an older main-<sha> exercises a real pending set.
// E2E_OVERLAP_MAX_REQUEST_MS is the slowest request through it that a safe plan allows (default 10000):
// `migrate` waits 5 s for a lock at a time, and a request queued behind that wait finishes late
// rather than failing, so only its time shows the stall.
// E2E_SKIP_BUILD=1 reuses an existing nocturne-api:e2e instead of building it.

import { spawn } from "node:child_process";
import { join } from "node:path";
import { clearCrashDumps, compose, composeCapture, composeRun, dockerEnv, E2E_DIR, ensureImages, reportFailure, run } from "./lib.ts";
import { type Seeded, type Snapshot, upgradeStack } from "./upgrade-data.ts";

const PROJECT = "nocturne-e2e-overlap";
const PREVIOUS = process.env.E2E_OVERLAP_PREVIOUS_API_IMAGE || "ghcr.io/nightscout/nocturne/nocturne-api:develop";
const NEXT = "nocturne-api:e2e";
// Its own ports, so it can run beside a live `pnpm e2e:up` stack and the upgrade test.
const ports = { E2E_API_PORT: "1650", E2E_WEB_PORT: "1651", E2E_POSTGRES_PORT: "1653", E2E_MOCKS_PORT: "1654", E2E_WEB_TLS_PORT: "1655" };
const API = `http://127.0.0.1:${ports.E2E_API_PORT}`;
const BASE_DOMAIN = `nocturne.localhost:${ports.E2E_WEB_PORT}`;
const TENANTS = 2;
const MAX_REQUEST_MS = Number(process.env.E2E_OVERLAP_MAX_REQUEST_MS ?? 10_000);
const { call, psql, host, snapshot, seedTenant, walkGlucoseStreams, assertSame } = upgradeStack(PROJECT, API, BASE_DOMAIN);

interface Plan {
  overlapSafe: boolean;
  lastApplied: string | null;
  pending: Array<{ id: string; overlap: "safe" | "unsafe" | "undeclared"; reason: string | null }>;
  unknownApplied: string[];
}

/** One request through the previous image: what it was, when it ended, and how long it took. */
interface Timed {
  what: string;
  endedAt: number;
  ms: number;
}

/** The columns, constraints and unique indexes of the public schema. */
interface Schema {
  columns: Map<string, { type: string; nullable: boolean; hasDefault: boolean }>;
  tables: Set<string>;
  constraints: Set<string>;
  uniqueIndexes: Set<string>;
}

const CONSTRAINT_KINDS: Record<string, string> = { c: "check", f: "foreign key", u: "unique", p: "primary key", x: "exclusion" };

function readSchema(): Schema {
  const rows = psql(`
    SELECT 'col|' || table_name || '|' || column_name || '|' || data_type
      || coalesce('(' || character_maximum_length || ')', '') || '|' || is_nullable || '|' || (column_default IS NOT NULL)::text
    FROM information_schema.columns WHERE table_schema = 'public'
    UNION ALL
    SELECT 'con|' || cl.relname || '|' || con.conname || '|' || con.contype::text
    FROM pg_constraint con JOIN pg_class cl ON cl.oid = con.conrelid JOIN pg_namespace n ON n.oid = cl.relnamespace
    WHERE n.nspname = 'public'
    UNION ALL
    SELECT 'uidx|' || t.relname || '|' || i.relname
    FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid JOIN pg_class t ON t.oid = x.indrelid
      JOIN pg_namespace n ON n.oid = t.relnamespace
    WHERE n.nspname = 'public' AND x.indisunique`).split("\n").filter(Boolean);
  const schema: Schema = { columns: new Map(), tables: new Set(), constraints: new Set(), uniqueIndexes: new Set() };
  for (const row of rows) {
    const [kind, table, name, a, b, c] = row.split("|");
    if (kind === "col") {
      schema.tables.add(table);
      schema.columns.set(`${table}.${name}`, { type: a, nullable: b === "YES", hasDefault: c === "true" });
    } else if (kind === "con") {
      schema.constraints.add(`${table}.${name} (${CONSTRAINT_KINDS[a] ?? a})`);
    } else if (kind === "uidx") {
      schema.uniqueIndexes.add(`${table}.${name}`);
    }
  }
  return schema;
}

/** `character varying(16)` to `character varying(64)`, or to unbounded, only widens. */
function widens(before: string, after: string): boolean {
  const b = before.match(/^(.*)\((\d+)\)$/);
  const a = after.match(/^(.*)\((\d+)\)$/);
  if (b === null) return false;
  return after === b[1] || (a !== null && a[1] === b[1] && Number(a[2]) >= Number(b[2]));
}

/**
 * What the migrated schema does to a version built against `before`: `breaks` are changes it cannot
 * survive; `notes` are new constraints and unique indexes on its tables, which refuse its writes
 * only when it writes what they forbid, so the traffic and the read-back judge them.
 */
function schemaDiff(before: Schema, after: Schema): { breaks: string[]; notes: string[] } {
  const breaks: string[] = [];
  const tableOf = (name: string) => name.split(".")[0];
  for (const table of before.tables) if (!after.tables.has(table)) breaks.push(`table ${table} is gone`);
  for (const [column, was] of before.columns) {
    const now = after.columns.get(column);
    if (!now) {
      if (after.tables.has(tableOf(column))) breaks.push(`column ${column} is gone`);
      continue;
    }
    if (now.type !== was.type && !widens(was.type, now.type)) breaks.push(`column ${column} changed type from ${was.type} to ${now.type}`);
    if (was.nullable && !now.nullable) breaks.push(`column ${column} became NOT NULL`);
  }
  for (const [column, now] of after.columns) {
    if (!before.columns.has(column) && before.tables.has(tableOf(column)) && !now.nullable && !now.hasDefault) {
      breaks.push(`column ${column} is new, NOT NULL and has no default`);
    }
  }
  const onOldTable = (name: string) => before.tables.has(tableOf(name));
  const notes = [
    ...[...after.constraints].filter((c) => !before.constraints.has(c) && onOldTable(c)).map((c) => `new constraint ${c}`),
    ...[...after.uniqueIndexes].filter((i) => !before.uniqueIndexes.has(i) && onOldTable(i)).map((i) => `new unique index ${i}`),
  ];
  return { breaks, notes };
}

/**
 * Writes an entry to `tenant` through the previous image every half second, reading entries and
 * treatments back each time, until stopped. Returns the dates it wrote, what failed, and each
 * request's time and the time each write ended. A v1 read
 * without a date bound covers the last four days, and leaves out a reading that shares a bucket with
 * the sample stream (which starts at most 72 hours back) or is within the duplicate window of the one
 * before it, so the entries start 94 hours back, a minute apart.
 */
function startTraffic(tenant: Seeded) {
  const written: number[] = [];
  const writes: Timed[] = [];
  const requests: Timed[] = [];
  const failures: string[] = [];
  let running = true;
  const h = { host: host(tenant.slug), secret: tenant.apiToken };
  const origin = Date.now() - 94 * 3_600_000;
  const timed = async (what: string, request: () => Promise<unknown>) => {
    const start = Date.now();
    try {
      await request();
    } finally {
      const endedAt = Date.now();
      requests.push({ what, endedAt, ms: endedAt - start });
    }
    return requests[requests.length - 1];
  };
  const loop = (async () => {
    for (let k = 0; running; k++) {
      const date = origin + k * 60_000;
      try {
        const write = await timed("POST /api/v1/entries", () =>
          call("POST", "/api/v1/entries", { ...h, body: [{ type: "sgv", sgv: 100 + (k % 50), date, direction: "Flat", device: "overlap-traffic" }] }));
        written.push(date);
        writes.push(write);
        await timed("GET /api/v1/entries.json", () => call("GET", "/api/v1/entries.json?count=10", h));
        await timed("GET /api/v1/treatments.json", () => call("GET", "/api/v1/treatments.json?count=10", h));
      } catch (err) {
        failures.push(err instanceof Error ? err.message : String(err));
      }
      await new Promise((resolve) => setTimeout(resolve, 500));
    }
  })();
  return {
    async stop() {
      running = false;
      await loop;
      return { written, writes, requests, failures };
    },
  };
}

/**
 * When the migrator role first holds a session: the moment `migrate` starts its work, which is later
 * than the start of its container by the time the host takes to start. Polled without blocking, so
 * the traffic's timings are not stretched.
 */
function watchMigratorSessions() {
  let first: number | undefined;
  let watching = true;
  const env = dockerEnv();
  const count = () =>
    new Promise<number>((resolve) => {
      const child = spawn("docker", ["compose", "-p", PROJECT, "-f", join(E2E_DIR, "docker-compose.yml"), "exec", "-T", "postgres",
        "psql", "-U", "postgres", "-d", "nocturne", "-tAc", "SELECT count(*) FROM pg_stat_activity WHERE usename = 'nocturne_migrator'"],
        { env, stdio: ["ignore", "pipe", "ignore"] });
      let out = "";
      child.stdout.on("data", (chunk) => (out += chunk));
      child.on("error", () => resolve(0));
      child.on("close", () => resolve(Number(out.trim()) || 0));
    });
  const loop = (async () => {
    while (watching && first === undefined) {
      const seenAt = Date.now();
      if ((await count()) > 0) first = seenAt;
      else await new Promise((resolve) => setTimeout(resolve, 200));
    }
  })();
  return {
    async stop() {
      watching = false;
      await loop;
      return first;
    },
  };
}

/** Where the traffic's readings are in the database, by state: what a read-back that misses them is missing. */
function trafficRows(): string {
  return psql(`
    SELECT state || ' x' || n FROM (
      SELECT (deleted_at IS NOT NULL)::text || '/' || is_duplicate::text || '/' || is_secondary_stream::text
        || '/' || (writer_grant_id IS NOT NULL)::text AS state, count(*) AS n
      FROM sensor_glucose WHERE device = 'overlap-traffic' GROUP BY 1) states`)
    .split("\n")
    .filter(Boolean)
    .map((row) => `deleted/duplicate/secondary/granted=${row}`)
    .join(", ");
}

function withTraffic(expected: Snapshot, written: number[]): Snapshot {
  return { ...expected, entries: [...expected.entries, ...written].sort((a, b) => a - b) };
}

async function main() {
  const started = Date.now();
  const env = { ...ports, NOCTURNE_API_IMAGE: PREVIOUS };
  const next = { ...env, NOCTURNE_API_IMAGE: NEXT };

  if (process.env.E2E_SKIP_BUILD !== "1") await ensureImages({ only: "api" });
  if ((await run("docker", ["pull", "--quiet", PREVIOUS])) !== 0) {
    console.warn(`[overlap] could not pull ${PREVIOUS}; using the local copy if there is one`);
  }

  await compose(PROJECT, ["down", "--volumes", "--remove-orphans", "--timeout", "5"], env);
  clearCrashDumps();
  try {
    // 1. The previous image on a fresh database, with data.
    console.log(`[overlap] starting ${PREVIOUS}`);
    if ((await compose(PROJECT, ["up", "-d", "--wait", "--wait-timeout", "300", "api"], env)) !== 0) {
      throw new Error(`${PREVIOUS} did not become healthy on a fresh database`);
    }
    const tenants: Seeded[] = [];
    for (let i = 0; i < TENANTS; i++) {
      const t = await seedTenant(i);
      tenants.push({ ...t, expected: await snapshot(t.slug, { token: t.accessToken }) });
    }

    // 2. What this checkout would apply, and how it is declared.
    const planRun = composeCapture(PROJECT, "api", ["migration-plan"], next, 180_000);
    if (planRun.timedOut || (planRun.code !== 0 && planRun.code !== 2)) {
      throw new Error(`migration-plan ${planRun.timedOut ? "did not finish" : `exited ${planRun.code}`}`);
    }
    const plan = JSON.parse(planRun.stdout) as Plan;
    if ((planRun.code === 0) !== plan.overlapSafe) {
      throw new Error(`migration-plan exited ${planRun.code} but printed overlapSafe=${plan.overlapSafe}`);
    }
    console.log(`[overlap] ${plan.pending.length} pending after ${plan.lastApplied}; overlapSafe=${plan.overlapSafe}`);
    for (const m of plan.pending) console.log(`[overlap]   ${m.id}: ${m.overlap}${m.reason ? ` (${m.reason})` : ""}`);
    if (plan.pending.length === 0) {
      console.log(`[overlap] this checkout adds no migration to ${PREVIOUS}; nothing to check`);
      return;
    }

    // 3. This checkout's migrate step beside the serving previous image, with traffic through it
    // before, during and after the step.
    const before = readSchema();
    const traffic = startTraffic(tenants[0]);
    await new Promise((resolve) => setTimeout(resolve, 3_000));
    console.log("[overlap] running `migrate` from nocturne-api:e2e beside the previous image");
    const containerStarted = Date.now();
    const migrator = watchMigratorSessions();
    const migrate = await composeRun(PROJECT, "api", { command: ["migrate"] }, next, 600_000);
    const migrateEnded = Date.now();
    const workStarted = await migrator.stop();
    const migrateStarted = workStarted ?? containerStarted;
    console.log(
      workStarted === undefined
        ? "[overlap] no session of the migrator role was seen; the step's window opens when its container started"
        : `[overlap] \`migrate\` connected ${workStarted - containerStarted} ms after its container started and ran ${migrateEnded - workStarted} ms`,
    );
    if (migrate.timedOut || migrate.code !== 0) {
      await traffic.stop();
      throw new Error(`\`migrate\` ${migrate.timedOut ? "did not finish" : `exited ${migrate.code}`} beside the previous image`);
    }
    await new Promise((resolve) => setTimeout(resolve, 5_000));
    const { written, writes, requests, failures } = await traffic.stop();
    const duringStep = writes.filter((w) => w.endedAt > migrateStarted && w.endedAt < migrateEnded).length;
    const slow = requests.filter((r) => r.ms > MAX_REQUEST_MS);
    const slowest = requests.reduce((max, r) => Math.max(max, r.ms), 0);
    console.log(
      `[overlap] the previous image took ${written.length} writes around the step, ${duringStep} of them during it; ` +
        `${failures.length} requests failed; the slowest took ${slowest} ms`,
    );
    console.log(`[overlap] its rows: ${trafficRows() || "none stored"}`);

    // 4. What the migrated schema did to the previous image.
    const { breaks, notes } = schemaDiff(before, readSchema());
    for (const note of notes) console.log(`[overlap] note: ${note}`);
    const findings = [
      ...breaks,
      ...failures.slice(0, 20).map((f) => `request through the previous image failed: ${f}`),
      ...slow.slice(0, 20).map((r) => `${r.what} through the previous image took ${r.ms} ms, over ${MAX_REQUEST_MS} ms`),
    ];
    if (duringStep === 0) {
      findings.push(`no write through the previous image ended while \`migrate\` ran (${migrateEnded - migrateStarted} ms), so the traffic did not test the overlap`);
    }
    for (const [i, t] of tenants.entries()) {
      const expected = i === 0 ? withTraffic(t.expected, written) : t.expected;
      try {
        assertSame(await snapshot(t.slug, { secret: t.apiToken }), expected, `${t.slug} through the previous image`);
      } catch (err) {
        findings.push(err instanceof Error ? err.message : String(err));
      }
    }

    if (findings.length > 0) {
      const list = findings.map((f) => `  - ${f}`).join("\n");
      if (plan.overlapSafe) {
        throw new Error(`every pending migration is declared overlap-safe, but the previous image broke beside them:\n${list}`);
      }
      console.log(`[overlap] the plan stops the previous image first, and it would have broken:\n${list}`);
    } else if (!plan.overlapSafe) {
      console.log("[overlap] the plan stops the previous image first; this run saw nothing break, which cannot rule out a rewrite");
    }

    // 5. This checkout, set to verify rather than apply, starts on the migrated database and reads it all.
    console.log("[overlap] replacing the previous image with nocturne-api:e2e, StartupMigrations=Verify");
    const verify = { ...next, E2E_STARTUP_MIGRATIONS: "Verify" };
    if ((await compose(PROJECT, ["up", "-d", "--wait", "--wait-timeout", "300", "--no-deps", "api"], verify)) !== 0) {
      throw new Error("nocturne-api:e2e with StartupMigrations=Verify did not become healthy after `migrate`");
    }
    for (const [i, t] of tenants.entries()) {
      await walkGlucoseStreams(t.slug);
      const expected = i === 0 ? withTraffic(t.expected, written) : t.expected;
      assertSame(await snapshot(t.slug, { secret: t.apiToken }), expected, `${t.slug} through this checkout`);
    }
    console.log(`[overlap] done in ${Math.round((Date.now() - started) / 1000)}s`);
  } catch (err) {
    reportFailure(PROJECT, { printLogs: false });
    throw err;
  } finally {
    if (process.env.E2E_KEEP_STACK !== "1") await compose(PROJECT, ["down", "--volumes", "--remove-orphans", "--timeout", "5"], env);
  }
}

main().catch((err) => {
  console.error(`[overlap] FAILED: ${err instanceof Error ? err.message : err}`);
  process.exit(1);
});
