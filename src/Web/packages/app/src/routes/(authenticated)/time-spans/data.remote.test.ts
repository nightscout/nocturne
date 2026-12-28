import { describe, it, expect, vi } from "vitest";
import { DeviceEventType, LegacyConsumableKind, StateSpanCategory } from "#lib/api/index.js";

const from = new Date(2026, 0, 10).getTime();
const hour = 3_600_000;
const to = from + 24 * hour;

const refused = async () => {
  throw Object.assign(new Error("forbidden"), { status: 403 });
};

const apiClient = {
  profileHistory: {
    getProfileHistory: vi.fn(refused),
    getProfileLanes: vi.fn(refused),
    getGlucoseTrace: vi.fn(async () => ({
      points: [{ mills: from + hour, average: 120, min: 100, max: 140 }],
      shortestGapMinutes: 300,
    })),
    getGlucoseAroundChange: vi.fn(refused),
  },
  chartData: { getBasalDeliverySpans: vi.fn(async () => []) },
  stateSpans: {
    getPumpModes: vi.fn(async () => ({
      data: [
        {
          id: "pm",
          category: StateSpanCategory.PumpMode,
          state: "Automatic",
          startMills: from - hour,
        },
      ],
    })),
    getOverrides: vi.fn(async () => ({
      data: [
        {
          id: "o",
          category: StateSpanCategory.Override,
          state: "Custom",
          startMills: from,
          givenName: "Running",
        },
      ],
    })),
    getActivities: vi.fn(async () => ({ data: [] })),
  },
  sleep: {
    getSessions: vi.fn(async () => ({
      data: [{ id: "s", startMills: from + hour, endMills: to + hour }],
    })),
  },
  deviceEvent: {
    getRenewals: vi.fn(async () => [
      {
        id: "site",
        mills: from + hour,
        eventType: DeviceEventType.SiteChange,
        renewal: LegacyConsumableKind.Site,
      },
      { id: "no-renewal", mills: from + 2 * hour, eventType: DeviceEventType.SiteChange },
      {
        mills: from + 3 * hour,
        eventType: DeviceEventType.PodActivated,
        renewal: LegacyConsumableKind.Site,
      },
      { id: "no-time", eventType: DeviceEventType.SiteChange, renewal: LegacyConsumableKind.Site },
    ]),
  },
};

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({ locals: { apiClient } }),
  query: (schemaOrFn: unknown, fn?: unknown) => fn ?? schemaOrFn,
}));

const remote = await import("./data.remote");
type Window = { from: number; to: number };
const overview = remote.getTimelineOverview as unknown as (
  i: Window
) => ReturnType<typeof remote.getTimelineOverview>;
const stage = remote.getTimelineStage as unknown as (
  i: Window
) => ReturnType<typeof remote.getTimelineStage>;

describe("therapy timeline reads", () => {
  it("leaves out a refused category and keeps the others", async () => {
    const data = await overview({ from, to });

    expect(data.history).toBeNull();
    expect(data.glucose?.points).toHaveLength(1);
    expect(data.glucose?.shortestGapMinutes).toBe(300);
  });

  it("clips spans to the window and runs an open one to its end", async () => {
    const data = await stage({ from, to });

    expect(data.lanes).toBeNull();
    expect(data.pumpModes).toEqual([
      expect.objectContaining({ id: "pm", state: "Automatic", startMills: from, endMills: to }),
    ]);
    expect(data.sleep).toEqual([
      expect.objectContaining({ startMills: from + hour, endMills: to }),
    ]);
  });

  it("ends an activity where the server says it can have run to", async () => {
    apiClient.stateSpans.getActivities.mockResolvedValueOnce({
      data: [
        { id: "over", startMills: from - 30 * hour, latestEndMills: from - 6 * hour },
        { id: "cut", startMills: from - 20 * hour, latestEndMills: from + 4 * hour },
        { id: "open", startMills: from - 500 * hour },
      ],
    } as never);

    const data = await stage({ from, to });

    expect(data.activities).toEqual([
      expect.objectContaining({ id: "cut", startMills: from, endMills: from + 4 * hour }),
      expect.objectContaining({ id: "open", startMills: from, endMills: to }),
    ]);
  });

  it("names an override by the name it was given", async () => {
    const data = await stage({ from, to });

    expect(data.overrides).toEqual([expect.objectContaining({ id: "o", state: "Running" })]);
  });

  it("passes the stage's glucose with the shortest gap it shows", async () => {
    const data = await stage({ from, to });

    expect(data.glucose?.points).toHaveLength(1);
    expect(data.glucose?.shortestGapMinutes).toBe(300);
  });

  it("draws each renewal the API serves with what it renews", async () => {
    const data = await stage({ from, to });

    expect(apiClient.deviceEvent.getRenewals).toHaveBeenCalledWith(
      new Date(from).toISOString(),
      new Date(to).toISOString(),
      1000
    );
    expect(data.deviceEvents).toEqual([
      { id: "site", mills: from + hour, renewal: LegacyConsumableKind.Site },
      {
        id: `event-${from + 3 * hour}-1`,
        mills: from + 3 * hour,
        renewal: LegacyConsumableKind.Site,
      },
    ]);
  });
});
