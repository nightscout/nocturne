import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import type { Bolus, CarbIntake, StateSpan } from "#lib/api/index.js";

const boluses: Bolus[] = [
  { id: "b-pump", insulin: 4, mills: 1_000, device: "pump-a" },
  { id: "b-pen", insulin: 2, mills: 2_000, device: "pen-b" },
];
const carbIntakes: CarbIntake[] = [
  { id: "c-pump", carbs: 40, mills: 3_000, device: "pump-a" },
  { id: "c-app", carbs: 25, mills: 4_000, device: "phone-c" },
];
const bgChecks = [{ id: "g-pump", mgdl: 110, mills: 5_000, device: "pump-a" }];
const notes = [{ id: "n-1", text: "walk", mills: 6_000 }];

const overrides: StateSpan[] = [{ id: "o-1", startMills: 7_000 }];
const temporaryTargets: StateSpan[] = [{ id: "t-1", startMills: 8_000 }];

const deletedFrom = vi.hoisted(() => vi.fn<(client: string, id: string) => Promise<void>>());
const deletes = (client: string) => (id: string) => deletedFrom(client, id);

const access = vi.hoisted(() => ({ share: false }));
const refusedToShare = <T>(answer: Promise<T>) =>
  access.share ? Promise.reject(Object.assign(new Error("Unauthorized"), { status: 401 })) : answer;

const kinds = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"] as const;

/** What the API was asked besides deletes, as the kind, the operation and its arguments. */
const asked: unknown[][] = [];
const client = <T>(kind: (typeof kinds)[number], data: T[]) => ({
  getAll: async (...args: unknown[]) => {
    asked.push([kind, "getAll", ...args]);
    return { data };
  },
  create: async (...args: unknown[]) => void asked.push([kind, "create", ...args]),
  update: async (...args: unknown[]) => void asked.push([kind, "update", ...args]),
});
const page = <T>(data: T[]) => Promise.resolve({ data });

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      apiClient: {
        bolus: { ...client("bolus", boluses), delete: deletes("bolus") },
        carbIntake: { ...client("carbs", carbIntakes), delete: deletes("carbIntake") },
        bGCheck: { ...client("bgCheck", bgChecks), delete: deletes("bGCheck") },
        note: {
          ...client("note", notes),
          ...(access.share && { getAll: async () => ({ data: [], withheld: true }) }),
          delete: deletes("note"),
        },
        deviceEvent: { ...client("deviceEvent", []), delete: deletes("deviceEvent") },
        basalInjection: { ...client("basalInjection", []), delete: deletes("basalInjection") },
        stateSpans: {
          getOverrides: () => refusedToShare(page(overrides)),
          getTemporaryTargetRuns: () => refusedToShare(Promise.resolve(temporaryTargets)),
          deleteStateSpan: deletes("stateSpans"),
        },
      },
    },
  }),
  query: (schema: unknown, fn: object) => Object.assign(fn, { schema }),
  command: (_schema: unknown, fn: unknown) => fn,
}));

vi.mock("#lib/api/report-range.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/api/report-range.js")>()),
  resolveReportRange: () =>
    Promise.resolve({
      startDate: "2026-01-01T00:00:00.000Z",
      endDate: "2026-01-03T23:59:59.999Z",
      dayCount: 3,
      timeZone: null,
      days: [],
    }),
}));

const { createEntry, deleteLogRecords, getTreatmentsData, updateEntry } =
  await import("./data.remote");

describe("Treatment Log data", () => {
  beforeEach(() => {
    asked.length = 0;
  });

  it("returns every entry kind and the resolved range the stats endpoint is asked for", async () => {
    const data = await (
      getTreatmentsData as unknown as (input?: unknown) => Promise<{
        boluses: Bolus[];
        carbIntakes: CarbIntake[];
        bgChecks: unknown[];
        notes: unknown[];
        deviceEvents: unknown[];
        basalInjections: unknown[];
        overrides: StateSpan[];
        temporaryTargets: StateSpan[];
        withheld: string[];
        dateRange: { from: string; to: string; dayCount: number };
      }>
    )();

    expect(data.boluses.map((b) => b.id)).toEqual(["b-pump", "b-pen"]);
    expect(data.carbIntakes.map((c) => c.id)).toEqual(["c-pump", "c-app"]);
    expect(data.bgChecks).toHaveLength(1);
    expect(data.notes).toHaveLength(1);
    expect(data.deviceEvents).toEqual([]);
    expect(data.basalInjections).toEqual([]);
    expect(data.overrides).toEqual(overrides);
    expect(data.temporaryTargets).toEqual(temporaryTargets);
    expect(data.withheld).toEqual([]);
    expect(data.dateRange).toEqual({
      from: "2026-01-01T00:00:00.000Z",
      to: "2026-01-03T23:59:59.999Z",
      dayCount: 3,
    });
  });

  it("reads the whole range of every kind", async () => {
    await getTreatmentsData();

    const range = ["2026-01-01T00:00:00.000Z", "2026-01-03T23:59:59.999Z"];
    expect(asked).toEqual(kinds.map((kind) => [kind, "getAll", ...range, 10_000]));
  });

  it.each(kinds)(
    "changes the stored %s on an edit, and creates one for a new record",
    async (kind) => {
      const data = { timestamp: "2026-01-02T08:30:00.000Z" };
      await updateEntry({ kind, id: "record-1", data } as never);
      await createEntry({ kind, data } as never);

      expect(asked).toEqual([
        [kind, "update", "record-1", data],
        [kind, "create", data],
      ]);
    }
  );
});

describe("Treatment Log data on a public share", () => {
  beforeEach(() => {
    access.share = true;
  });
  afterEach(() => {
    access.share = false;
  });

  it("serves the records that are shared and names the kinds that are not", async () => {
    const data = await (getTreatmentsData as unknown as () => Promise<Record<string, unknown[]>>)();

    expect(data.boluses).toHaveLength(2);
    expect(data.notes).toEqual([]);
    expect(data.overrides).toEqual([]);
    expect(data.temporaryTargets).toEqual([]);
    expect(data.withheld).toEqual(["note", "override", "temporaryTarget"]);
  });
});

describe("Treatment Log delete", () => {
  const clients = [
    ["bolus", "bolus"],
    ["carbs", "carbIntake"],
    ["bgCheck", "bGCheck"],
    ["note", "note"],
    ["deviceEvent", "deviceEvent"],
    ["basalInjection", "basalInjection"],
    ["override", "stateSpans"],
    ["temporaryTarget", "stateSpans"],
  ] as const;

  beforeEach(() => {
    deletedFrom.mockReset().mockResolvedValue();
  });

  it.each(clients)("deletes a record of kind %s through %s", async (kind, client) => {
    expect(await deleteLogRecords([{ id: "x-1", kind }])).toEqual([null]);

    expect(deletedFrom.mock.calls).toEqual([[client, "x-1"]]);
  });

  it("goes on after a refusal, and answers each record in its place", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const refusals: Record<string, unknown> = {
      "o-1": { status: 404 },
      "t-1": { status: 403, response: JSON.stringify({ code: "missing_scope", detail: "secret" }) },
      "n-1": new TypeError("fetch failed"),
    };
    deletedFrom.mockImplementation((_, id) =>
      id in refusals ? Promise.reject(refusals[id]) : Promise.resolve()
    );

    const answers = await deleteLogRecords([
      { id: "o-1", kind: "override" },
      { id: "t-1", kind: "temporaryTarget" },
      { id: "n-1", kind: "note" },
      { id: "b-pen", kind: "bolus" },
    ]);

    expect(answers).toEqual([
      { status: 404, code: undefined },
      { status: 403, code: "missing_scope" },
      { status: undefined, code: undefined },
      null,
    ]);
    expect(deletedFrom).toHaveBeenCalledTimes(4);
  });
});
