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

const page = <T>(data: T[]) => Promise.resolve({ data });

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      apiClient: {
        bolus: { getAll: () => page(boluses), delete: deletes("bolus") },
        carbIntake: { getAll: () => page(carbIntakes), delete: deletes("carbIntake") },
        bGCheck: { getAll: () => page(bgChecks), delete: deletes("bGCheck") },
        note: {
          getAll: () =>
            access.share ? Promise.resolve({ data: [], withheld: true }) : page(notes),
          delete: deletes("note"),
        },
        deviceEvent: { getAll: () => page([]), delete: deletes("deviceEvent") },
        basalInjection: { getAll: () => page([]), delete: deletes("basalInjection") },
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
  form: (_schema: unknown, fn: unknown) => fn,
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

const { bulkDeleteEntries, deleteEntryForm, getTreatmentsData } = await import("./data.remote");

describe("Treatment Log data", () => {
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

  it.each(clients)("deletes a record of kind %s through %s", async (entryKind, client) => {
    const submit = deleteEntryForm as unknown as (input: object, issue: object) => Promise<unknown>;

    await submit({ entryId: "x-1", entryKind }, {});

    expect(deletedFrom.mock.calls).toEqual([[client, "x-1"]]);
  });

  it("deletes a mixed selection and names the records that failed", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    deletedFrom.mockImplementation((_, id) =>
      id === "t-1" ? Promise.reject(new Error("refused")) : Promise.resolve()
    );

    const result = await bulkDeleteEntries([
      { id: "b-pen", kind: "bolus" },
      { id: "o-1", kind: "override" },
      { id: "t-1", kind: "temporaryTarget" },
    ]);

    expect(result).toEqual({
      success: false,
      deletedEntryIds: ["b-pen", "o-1"],
      failedEntryIds: ["t-1"],
    });
  });
});
