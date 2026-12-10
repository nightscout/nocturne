import { describe, expect, it } from "vitest";
import {
  DashboardVisibility,
  NotificationUrgency,
  type TrackerDefinitionDto,
  type TrackerInstanceDto,
} from "#lib/api/index.js";
import { visibleTrackerInstances } from "./tracker-pill-visibility.js";

const NOW = Date.parse("2026-01-02T00:00:00Z");
const DEF = "0196c3a0-0000-7000-8000-000000000001";

const instanceReaching = (
  urgency: NotificationUrgency
): TrackerInstanceDto => ({
  definitionId: DEF,
  schedule: [{ urgency, firesAt: "2026-01-01T00:00:00Z" }],
});

const shows = (
  dashboardVisibility: DashboardVisibility | undefined,
  instance: TrackerInstanceDto
) =>
  visibleTrackerInstances(
    [instance],
    [{ id: DEF, dashboardVisibility } as TrackerDefinitionDto],
    NOW
  ).length === 1;

describe("visibleTrackerInstances", () => {
  it("shows a tracker once it reaches its definition's visibility", () => {
    const warned = instanceReaching(NotificationUrgency.Warn);
    expect(shows(DashboardVisibility.Warn, warned)).toBe(true);
    expect(shows(DashboardVisibility.Hazard, warned)).toBe(false);
    expect(shows(DashboardVisibility.Info, warned)).toBe(true);
  });

  it("shows a tracker that has reached no step only when the visibility is Always", () => {
    const unreached: TrackerInstanceDto = {
      definitionId: DEF,
      schedule: [
        { urgency: NotificationUrgency.Info, firesAt: "2026-01-03T00:00:00Z" },
      ],
    };
    expect(shows(DashboardVisibility.Always, unreached)).toBe(true);
    expect(shows(DashboardVisibility.Info, unreached)).toBe(false);
  });

  it("never shows a tracker whose visibility is Off", () => {
    expect(
      shows(
        DashboardVisibility.Off,
        instanceReaching(NotificationUrgency.Urgent)
      )
    ).toBe(false);
  });

  it("reads a definition with no visibility as Always", () => {
    expect(shows(undefined, { definitionId: DEF })).toBe(true);
  });

  it("hides an instance with no definition", () => {
    expect(
      visibleTrackerInstances(
        [{ definitionId: "other" }],
        [{ id: DEF } as TrackerDefinitionDto],
        NOW
      )
    ).toEqual([]);
  });
});
