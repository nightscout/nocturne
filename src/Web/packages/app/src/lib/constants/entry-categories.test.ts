import { describe, it, expect } from "vitest";
import {
  filterLogRecords,
  isLogCategoryFilter,
  countLogRecords,
  mergeEntryRecords,
  mergeLogRecords,
  type LogRecord,
} from "./entry-categories";

const entries = mergeEntryRecords({
  boluses: [{ id: "bolus-1", insulin: 3, mills: 1_000, bolusType: "Square" }],
  carbIntakes: [{ id: "carbs-1", carbs: 30, mills: 2_000, app: "meal-logger" }],
  bgChecks: [{ id: "bg-1", mgdl: 120, mills: 3_000, glucoseType: "Finger" }],
  notes: [
    { id: "note-1", text: "Evening walk", mills: 4_000 },
    { id: "note-2", eventType: "Announcement", mills: 4_500 },
  ],
  deviceEvents: [
    { id: "dev-1", eventType: "Site Change", mills: 5_000 },
    { id: "dev-2", notes: "replaced reservoir", mills: 5_500, device: "pump-x" },
  ],
  basalInjections: [
    {
      id: "basal-1",
      mills: 6_000,
      insulinContext: { insulinName: "Longacting-A" },
      notes: "left thigh",
    },
  ],
} as Parameters<typeof mergeEntryRecords>[0]);

const records: LogRecord[] = mergeLogRecords(entries, {
  overrides: [
    { id: "override-1", state: "Custom", givenName: "Jogging", startMills: 1_500, source: "Loop" },
  ],
  temporaryTargets: [
    {
      id: "target-1",
      state: "Active",
      givenName: "Eating soon",
      startMills: 7_000,
      source: "aaps",
    },
  ],
});

const idsFor = (category: string, search: string) =>
  filterLogRecords(records, { category: category as never, search }).map((r) => r.data.id);

describe("isLogCategoryFilter", () => {
  it("accepts 'all' and every category id", () => {
    for (const value of [
      "all",
      "bolus",
      "carbs",
      "bgCheck",
      "note",
      "deviceEvent",
      "basalInjection",
      "override",
      "temporaryTarget",
    ]) {
      expect(isLogCategoryFilter(value)).toBe(true);
    }
  });

  it("rejects null, unknown ids and inherited object keys", () => {
    expect(isLogCategoryFilter(null)).toBe(false);
    expect(isLogCategoryFilter("")).toBe(false);
    expect(isLogCategoryFilter("insulin")).toBe(false);
    expect(isLogCategoryFilter("toString")).toBe(false);
  });
});

describe("mergeLogRecords", () => {
  it("places a span at its start among the entries, newest first", () => {
    expect(records[0].data.id).toBe("target-1");
    expect(records.slice(-2).map((r) => r.data.id)).toEqual(["override-1", "bolus-1"]);
  });

  it("counts each kind", () => {
    expect(countLogRecords(records)).toMatchObject({
      all: records.length,
      bolus: 1,
      override: 1,
      temporaryTarget: 1,
    });
  });
});

describe("filterLogRecords search", () => {
  it("matches a BG check by its glucose type", () => {
    expect(idsFor("all", "finger")).toEqual(["bg-1"]);
  });

  it("matches notes by text and by event type", () => {
    expect(idsFor("all", "evening walk")).toEqual(["note-1"]);
    expect(idsFor("all", "announcement")).toEqual(["note-2"]);
  });

  it("matches device events by event type and by notes", () => {
    expect(idsFor("all", "site change")).toEqual(["dev-1"]);
    expect(idsFor("all", "reservoir")).toEqual(["dev-2"]);
  });

  it("matches basal injections by insulin name and notes", () => {
    expect(idsFor("all", "longacting-a")).toEqual(["basal-1"]);
    expect(idsFor("all", "thigh")).toEqual(["basal-1"]);
  });

  it("matches overrides and temporary targets by name, kind and source", () => {
    expect(idsFor("all", "jogging")).toEqual(["override-1"]);
    expect(idsFor("all", "overrides")).toEqual(["override-1"]);
    expect(idsFor("all", "loop")).toEqual(["override-1"]);
    expect(idsFor("all", "temporary targets")).toEqual(["target-1"]);
    expect(idsFor("override", "")).toEqual(["override-1"]);
    expect(idsFor("temporaryTarget", "")).toEqual(["target-1"]);
  });

  it("matches on the category name, the bolus type and the source app", () => {
    expect(idsFor("all", "device events")).toEqual(["dev-2", "dev-1"]);
    expect(idsFor("all", "square")).toEqual(["bolus-1"]);
    expect(idsFor("all", "meal-logger")).toEqual(["carbs-1"]);
  });

  it("keeps every record of a category named in the reader's language", () => {
    const named = (category: "all" | "note") =>
      filterLogRecords(records, { category, search: "finger", named: ["bolus"] }).map(
        (r) => r.data.id
      );

    expect(named("all")).toEqual(["bg-1", "bolus-1"]);
    expect(named("note")).toEqual([]);
  });

  it("applies the category before the search", () => {
    expect(idsFor("note", "reservoir")).toEqual([]);
    expect(idsFor("deviceEvent", "pump-x")).toEqual(["dev-2"]);
  });

  it("ignores surrounding whitespace and keeps everything for a blank search", () => {
    expect(idsFor("all", "  FINGER  ")).toEqual(["bg-1"]);
    expect(idsFor("all", "   ")).toHaveLength(records.length);
  });
});
