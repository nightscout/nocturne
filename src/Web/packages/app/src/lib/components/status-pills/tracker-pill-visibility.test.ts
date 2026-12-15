import { describe, expect, it } from "vitest";
import type { TrackerDefinitionDto, TrackerInstanceDto } from "#lib/api/index.js";
import { visibleTrackerInstances } from "./tracker-pill-visibility.js";

const NOW = Date.parse("2026-01-02T00:00:00Z");
const DEF = "0196c3a0-0000-7000-8000-000000000001";
const DEFINITIONS = [{ id: DEF } as TrackerDefinitionDto];

const instance = (shownFrom: string | undefined): TrackerInstanceDto => ({
  definitionId: DEF,
  shownFrom,
});

const shows = (shownFrom: string | undefined, now = NOW) =>
  visibleTrackerInstances([instance(shownFrom)], DEFINITIONS, now).length === 1;

describe("visibleTrackerInstances", () => {
  it("shows a tracker once the server's show time has passed, and not before", () => {
    expect(shows("2026-01-01T23:59:59Z")).toBe(true);
    expect(shows("2026-01-02T00:00:00Z")).toBe(true);
    expect(shows("2026-01-02T00:00:01Z")).toBe(false);
  });

  it("never shows a tracker the server gave no show time", () => {
    expect(shows(undefined)).toBe(false);
  });

  it("hides an instance with no definition", () => {
    expect(
      visibleTrackerInstances(
        [{ definitionId: "other", shownFrom: "2026-01-01T00:00:00Z" }],
        DEFINITIONS,
        NOW
      )
    ).toEqual([]);
  });
});
