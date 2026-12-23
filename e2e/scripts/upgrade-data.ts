// The data the upgrade scripts write with an older API image and read back after a newer one has
// migrated: a few tenants with sample data, entries, treatments, a lab result, a share link, a
// connector with a secret and an api-secret credential, and the snapshot each must still read as.

import { createHash } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { capture, E2E_DIR, REPO_ROOT } from "./lib.ts";

export interface Seeded {
  slug: string;
  accessToken: string;
  apiToken: string;
  expected: Snapshot;
}

export interface Snapshot {
  entries: number[];
  /**
   * Each distinct `eventType@created_at` served. Distinct, because a release before #2308 served a
   * treatment's notes as a second document of the same event type and time, which a later one
   * serves on the treatment itself: the same treatments read back, one document each.
   */
  treatments: string[];
  alertRules: string[];
  share: { enabled: boolean; fullHistory: boolean; scopes: string[] } | null;
  connectorUrl: unknown;
  connectorActive: boolean;
  labResults: number | null;
}

export class HttpError extends Error {
  readonly status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

/**
 * The migrations this checkout ships, by the id in each `[Migration("...")]` attribute: the
 * baseline's file is named `_Baseline` but keeps the id of the last migration it replaced.
 */
export function checkoutMigrations(): string[] {
  const dir = join(REPO_ROOT, "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations");
  return readdirSync(dir)
    .filter((f) => /^\d{14}_\w+\.Designer\.cs$/.test(f))
    .map((f) => {
      const id = /\[Migration\("([^"]+)"\)\]/.exec(readFileSync(join(dir, f), "utf8"))?.[1];
      if (!id) throw new Error(`${f} has no [Migration] attribute`);
      return id;
    });
}

/**
 * The helpers for one compose project, whose API listens on `api` and whose tenants are hosts under
 * `baseDomain`.
 */
export function upgradeStack(project: string, api: string, baseDomain: string) {
  async function call<T>(method: string, path: string, opts: { host?: string; token?: string; secret?: string; body?: unknown } = {}): Promise<T> {
    const headers: Record<string, string> = { accept: "application/json" };
    if (opts.host) headers["x-forwarded-host"] = opts.host;
    if (opts.token) headers.authorization = `Bearer ${opts.token}`;
    if (opts.secret) headers["api-secret"] = opts.secret;
    if (opts.body !== undefined) headers["content-type"] = "application/json";
    const res = await fetch(api + path, { method, headers, body: opts.body === undefined ? undefined : JSON.stringify(opts.body) });
    const text = await res.text();
    if (!res.ok) throw new HttpError(res.status, `${method} ${path} -> HTTP ${res.status}: ${text.slice(0, 400)}`);
    return (text ? JSON.parse(text) : undefined) as T;
  }

  /**
   * A step the previous release may predate (its endpoint answers 404): skipped there, and the
   * matching snapshot field is then left out of the comparison.
   */
  async function optional<T>(step: () => Promise<T>): Promise<T | null> {
    try {
      return await step();
    } catch (err) {
      if (err instanceof HttpError && err.status === 404) return null;
      throw err;
    }
  }

  function psql(sql: string): string {
    return capture("docker", ["compose", "-p", project, "-f", join(E2E_DIR, "docker-compose.yml"), "exec", "-T", "postgres",
      "psql", "-U", "postgres", "-d", "nocturne", "-tAc", sql]).trim();
  }

  const host = (slug: string) => `${slug}.${baseDomain}`;

  /**
   * The host of the stored connector address. Reads mask everything after it (and a newer release
   * may show it in another form), so the host is what stays comparable across releases.
   */
  function connectorHost(url: unknown): unknown {
    if (typeof url !== "string") return url;
    return url.replace(/^[a-z]+:\/\//i, "").split("/")[0];
  }

  async function snapshot(slug: string, auth: { token?: string; secret?: string }): Promise<Snapshot> {
    const h = { host: host(slug), ...auth };
    const entries = await call<Array<{ date: number }>>("GET", "/api/v1/entries.json?count=5000", h);
    const treatments = await call<Array<{ eventType: string; created_at: string }>>("GET", "/api/v1/treatments.json?count=5000", h);
    const rules = await call<Array<{ name: string }>>("GET", "/api/v4/alert-rules", h);
    const share = await optional(() => call<NonNullable<Snapshot["share"]>>("GET", "/api/v4/share", h));
    const connector = await call<{ configuration: { url?: unknown }; isActive: boolean }>("GET", "/api/v4/connectors/config/nightscout", h);
    const labs = await optional(() => call<unknown[]>("GET", "/api/v4/lab-results/hba1c", h));
    return {
      entries: entries.map((e) => e.date).sort((a, b) => a - b),
      treatments: [...new Set(treatments.map((t) => `${t.eventType}@${Date.parse(t.created_at)}`))].sort(),
      alertRules: rules.map((r) => r.name).sort(),
      share: share && { enabled: share.enabled, fullHistory: share.fullHistory, scopes: [...share.scopes].sort() },
      connectorUrl: connectorHost(connector.configuration.url),
      connectorActive: connector.isActive,
      labResults: labs && labs.length,
    };
  }

  async function seedTenant(i: number): Promise<Omit<Seeded, "expected">> {
    const slug = `upgrade-${i}-${createHash("sha1").update(`${Date.now()}-${i}`).digest("hex").slice(0, 6)}`;
    const seeded = await call<{ accessToken: string }>("POST", "/api/v4/dev-only/admin/seed-tenant", {
      body: { slug, displayName: `Upgrade ${i}`, ownerUsername: `owner-${i}`, sampleData: true, sampleDataDays: 2 },
    });
    const h = { host: host(slug), token: seeded.accessToken };
    const now = Date.now();
    await call("POST", "/api/v1/entries", {
      ...h,
      body: Array.from({ length: 36 }, (_, k) => ({ type: "sgv", sgv: 90 + i * 10 + k, date: now - (k + 1) * 150_000 - 3_600_000, direction: "Flat", device: `upgrade-uploader-${i}` })),
    });
    await call("POST", "/api/v1/treatments", {
      ...h,
      body: [
        { eventType: "Meal Bolus", created_at: new Date(now - 2 * 3_600_000).toISOString(), insulin: 3 + i, carbs: 40 + i, enteredBy: "upgrade" },
        { eventType: "Note", created_at: new Date(now - 3 * 3_600_000).toISOString(), notes: `upgrade tenant ${i}`, enteredBy: "upgrade" },
      ],
    });
    await optional(() => call("POST", "/api/v4/lab-results/hba1c", { ...h, body: { measuredAt: new Date(now - 10 * 86_400_000).toISOString(), valuePercent: 6 + i / 10, note: "upgrade" } }));
    if (await optional(() => call("POST", "/api/v4/share/rotate", h)) && i % 2 === 0) {
      await call("PUT", "/api/v4/share/full-history", { ...h, body: { fullHistory: true } });
    }
    // An enabled connector would sync from the mock, whose records move with the clock, and the
    // tenant would gain them between the snapshots.
    const connector = await call<{ isActive: boolean }>("PUT", "/api/v4/connectors/config/nightscout", { ...h, body: { url: "http://mocks:8080/nightscout", enabled: false } });
    if (connector.isActive !== false) throw new Error(`${slug}: the Nightscout connector was not saved disabled`);
    await call("PUT", "/api/v4/connectors/config/nightscout/secrets", { ...h, body: { apiSecret: "e2e-fake-nightscout-secret" } });
    const grant = await call<{ token: string }>("POST", "/api/auth/direct-grants", { ...h, body: { label: "upgrade", scopes: ["*"] } });
    tieCgms(slug, i);
    await walkGlucoseStreams(slug);
    return { slug, accessToken: seeded.accessToken, apiToken: grant.token };
  }

  /**
   * Ties the tenant's CGMs on every key of `PatientDevicePriority` but the id, as releases up to
   * v0.4.1 seeded them, so the snapshot holds only while a newer release leaves the choice to the id.
   * The id order agrees with the order of what describes the device in the even tenants and is the
   * reverse of it in the odd ones, so a release that compares any of that before the id serves the
   * other CGM in at least one tenant, whatever ids the seed drew.
   */
  function tieCgms(slug: string, i: number) {
    const labels = "serial_number, catalog_id, manufacturer, model";
    const tied = Number(psql(`WITH cgm AS (
        SELECT d.*, row_number() OVER (ORDER BY d.id) AS by_id,
               row_number() OVER (ORDER BY d.serial_number ${i % 2 === 0 ? "ASC" : "DESC"}) AS by_label,
               min(d.start_date) OVER () AS start, min(d.sys_created_at) OVER () AS created
        FROM patient_devices d JOIN tenants t ON t.id = d.tenant_id
        WHERE t.slug = '${slug}' AND d.device_category = 'CGM' AND d.deleted_at IS NULL),
      tied AS (
        UPDATE patient_devices d
        SET rank = NULL, start_date = own.start, sys_created_at = own.created,
            (${labels}) = (SELECT ${labels} FROM cgm WHERE cgm.by_label = own.by_id)
        FROM cgm own WHERE own.id = d.id RETURNING 1)
      SELECT count(*) FROM tied`));
    if (tied < 2) throw new Error(`${slug}: the sample seed made ${tied} CGMs, and a tie needs two`);
  }

  /**
   * Asks the serving release for its daily walk of the tenant's glucose streams now, and waits until
   * no walk is due, held or failing. Without it a changed device order shows only when a walk happens
   * to come due during the run.
   */
  async function walkGlucoseStreams(slug: string) {
    psql(`INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
      SELECT gen_random_uuid(), 'glucose-stream-recompute', id, now(), 0 FROM tenants WHERE slug = '${slug}'
      ON CONFLICT (job, tenant_id) DO UPDATE SET next_due_at = EXCLUDED.next_due_at`);
    const pending = `SELECT count(*) FROM job_ledger j JOIN tenants t ON t.id = j.tenant_id
      WHERE t.slug = '${slug}' AND j.job LIKE 'glucose-stream-recompute%'
        AND (j.lease_holder IS NOT NULL OR j.next_due_at <= now() OR j.attempts > 0)`;
    const deadline = Date.now() + 120_000;
    while (Number(psql(pending)) > 0) {
      if (Date.now() > deadline) throw new Error(`${slug}: the walk of its glucose streams did not finish in 120s`);
      await new Promise((resolve) => setTimeout(resolve, 1_000));
    }
  }

  /** Drops the fields the previous release could not report, then compares. */
  function assertSame(actual: Snapshot, expected: Snapshot, what: string) {
    const known = Object.fromEntries(Object.entries(actual).filter(([k]) => expected[k as keyof Snapshot] !== null));
    const before = Object.fromEntries(Object.entries(expected).filter(([, v]) => v !== null));
    assertEqual(known, before, what);
  }

  function assertEqual(actual: Record<string, unknown>, expected: Record<string, unknown>, what: string) {
    if (JSON.stringify(actual) === JSON.stringify(expected)) return;
    const changed = Object.keys(expected)
      .filter((key) => JSON.stringify(actual[key]) !== JSON.stringify(expected[key]))
      .map((key) => {
        const [before, after] = [expected[key], actual[key]];
        if (!Array.isArray(before) || !Array.isArray(after)) return `  ${key}: ${JSON.stringify(before)} -> ${JSON.stringify(after)}`;
        const [b, f] = [before.map((v) => JSON.stringify(v)), after.map((v) => JSON.stringify(v))];
        const lost = b.filter((v) => !f.includes(v)).slice(0, 20).join(", ") || "none";
        const gained = f.filter((v) => !b.includes(v)).slice(0, 20).join(", ") || "none";
        return `  ${key} (${b.length} -> ${f.length}): lost ${lost}; gained ${gained}`;
      });
    throw new Error(`${what} changed across the upgrade:\n${changed.join("\n")}`);
  }

  return { call, optional, psql, host, snapshot, seedTenant, walkGlucoseStreams, assertSame };
}
