import { beforeEach, describe, it, expect, vi } from "vitest";
import type { Bolus, CarbIntake } from "#lib/api/index.js";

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

const kinds = ["bolus", "carbs", "bgCheck", "note", "deviceEvent", "basalInjection"] as const;

/** What the API was asked, as the kind, the operation and its arguments. */
const asked: unknown[][] = [];
const refused = new Set<string>();

const reads =
  <T>(kind: string, data: T[]) =>
  (...args: unknown[]) => {
    asked.push([kind, "getAll", ...args]);
    return Promise.resolve({ data });
  };
const writes = (kind: string) =>
  Object.fromEntries(
    ["create", "update", "delete"].map((operation) => [
      operation,
      async (...args: unknown[]) => {
        asked.push([kind, operation, ...args]);
        if (refused.has(String(args[0]))) throw new Error("refused");
      },
    ])
  );

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      apiClient: {
        bolus: { ...writes("bolus"), getAll: reads("bolus", boluses) },
        carbIntake: { ...writes("carbs"), getAll: reads("carbs", carbIntakes) },
        bGCheck: { ...writes("bgCheck"), getAll: reads("bgCheck", bgChecks) },
        note: { ...writes("note"), getAll: reads("note", notes) },
        deviceEvent: { ...writes("deviceEvent"), getAll: reads("deviceEvent", []) },
        basalInjection: { ...writes("basalInjection"), getAll: reads("basalInjection", []) },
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

const { bulkDeleteEntries, createEntry, getTreatmentsData, updateEntry } =
  await import("./data.remote");

describe("Treatment Log data", () => {
  beforeEach(() => {
    asked.length = 0;
    refused.clear();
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
        dateRange: { from: string; to: string; dayCount: number };
      }>
    )();

    expect(data.boluses.map((b) => b.id)).toEqual(["b-pump", "b-pen"]);
    expect(data.carbIntakes.map((c) => c.id)).toEqual(["c-pump", "c-app"]);
    expect(data.bgChecks).toHaveLength(1);
    expect(data.notes).toHaveLength(1);
    expect(data.deviceEvents).toEqual([]);
    expect(data.basalInjections).toEqual([]);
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

  it("deletes each record of a bulk delete by its kind, and names the ones that failed", async () => {
    vi.spyOn(console, "error").mockImplementationOnce(() => {});
    refused.add("carbs-1");
    const items = kinds.map((kind) => ({ kind, id: `${kind}-1` }));

    expect(await bulkDeleteEntries(items)).toEqual({
      success: false,
      deletedEntryIds: ["bolus-1", "bgCheck-1", "note-1", "deviceEvent-1", "basalInjection-1"],
      failedEntryIds: ["carbs-1"],
    });
    expect(asked).toEqual(kinds.map((kind) => [kind, "delete", `${kind}-1`]));
  });
});
