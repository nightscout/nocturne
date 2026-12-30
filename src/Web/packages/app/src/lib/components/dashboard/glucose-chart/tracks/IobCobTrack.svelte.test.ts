import { render } from "vitest-browser-svelte";
import { describe, it, expect, vi } from "vitest";
import { MealPeriod } from "#lib/api/index.js";
import Harness from "./IobCobTrackHarness.test.svelte";
import { computeNightscoutTrackLayout } from "@nocturne/charts/core";

const baseTime = new Date("2026-01-01T12:00:00Z").getTime();
const minutes = (n: number) => new Date(baseTime + n * 60 * 1000);

const meal = { time: minutes(60), carbs: 40, treatmentId: "meal1", recordId: "carbs1" };
const offset = {
  time: minutes(90),
  carbs: 15,
  treatmentId: "meal1",
  recordId: "carbs1",
  isOffset: true,
};

function carbGlyphs(container: HTMLElement): SVGPolygonElement[] {
  return Array.from(container.querySelectorAll("polygon"));
}

describe("IobCobTrack IOB area", () => {
  it("draws a negative IOB series below the zero line", async () => {
    const iobData = [0, 30, 60, 90, 120, 150, 180].map((m) => ({ time: minutes(m), value: -1 }));
    const { container } = await render(Harness, { iobData, minIob: -2, maxIob: 2 });

    // The IOB track is the bottom 18% of the 300px chart, so its zero line sits halfway down it.
    const trackTop = 300 * (1 - 0.18);
    const zeroY = trackTop + (300 - trackTop) / 2;

    await vi.waitFor(() => {
      const area = container.querySelector<SVGPathElement>("path.fill-iob-basal\\/60");
      expect(area).not.toBeNull();
      const box = area!.getBBox();
      expect(box.height).toBeGreaterThan(1);
      expect(box.y).toBeGreaterThanOrEqual(zeroY - 0.5);
      expect(box.y + box.height).toBeLessThanOrEqual(300 + 0.5);
    });
  });
});

describe("IobCobTrack with an IOB range the server sent empty", () => {
  const iobData = [0, 60, 120].map((m) => ({ time: minutes(m), value: 1 }));
  const cobData = [0, 60, 120].map((m) => ({ time: minutes(m), value: 30 }));
  const bolus = { time: minutes(60), insulin: 2, treatmentId: "bolus1" };

  it("draws the bolus and carb markers and no IOB or COB path when the COB range is empty too", async () => {
    const { container } = await render(Harness, {
      minIob: 0,
      maxIob: 0,
      maxCob: 0,
      iobData,
      cobData,
      carbMarkers: [meal],
      bolusMarkers: [bolus],
    });

    await vi.waitFor(() => expect(carbGlyphs(container).length).toBeGreaterThanOrEqual(2));
    expect(container.textContent).toContain("IOB/COB");
    expect(container.querySelector("path.fill-iob-basal\\/60")).toBeNull();
    expect(container.querySelector("path.fill-carbs\\/40")).toBeNull();
  });

  it("draws the COB path and no IOB path when only the COB range is not empty", async () => {
    const { container } = await render(Harness, {
      minIob: 0,
      maxIob: 0,
      maxCob: 30,
      iobData,
      cobData,
    });

    await vi.waitFor(() => expect(container.querySelector("path.fill-carbs\\/40")).not.toBeNull());
    expect(container.querySelector("path.fill-iob-basal\\/60")).toBeNull();
  });

  it("draws COB above the IOB maximum inside the lane", async () => {
    const { container } = await render(Harness, {
      minIob: 0,
      maxIob: 1,
      maxCob: 60,
      iobData,
      cobData: [0, 60, 120].map((m) => ({ time: minutes(m), value: 60 })),
    });

    const trackTop = 300 * (1 - 0.18);
    await vi.waitFor(() => {
      const area = container.querySelector<SVGPathElement>("path.fill-carbs\\/40");
      expect(area).not.toBeNull();
      expect(area!.getBBox().y).toBeGreaterThanOrEqual(trackTop - 0.5);
    });
  });

  it("draws no lane when there are no markers and both ranges are empty", async () => {
    const { container } = await render(Harness, { minIob: 0, maxIob: 0, maxCob: 0 });

    await new Promise((r) => setTimeout(r, 50));
    expect(container.textContent).not.toContain("IOB/COB");
    expect(container.querySelector("path.fill-iob-basal\\/60")).toBeNull();
  });
});

describe("IobCobTrack where the amount on board is not known", () => {
  const known = (value: number) =>
    [0, 30, 60, 90, 120, 150, 180].map((m) => ({
      time: minutes(m),
      value: m === 90 ? null : value,
    }));

  it.each([
    ["COB", { cobData: known(30), maxCob: 30 }, "path.fill-carbs\\/40"],
    ["IOB", { iobData: known(2) }, "path.fill-iob-basal\\/60"],
  ])("leaves a gap in the %s area, not a fall to 0", async (_, series, selector) => {
    const { container } = await render(Harness, { minIob: 0, maxIob: 2, ...series });

    const stretches = () =>
      container.querySelector(selector)?.getAttribute("d")?.match(/M/g)?.length;
    await expect.poll(stretches).toBe(2);
  });
});

describe("IobCobTrack carb markers", () => {
  it("renders a meal and its offset marker that share one treatmentId", async () => {
    const { container } = await render(Harness, { carbMarkers: [meal, offset] });

    await vi.waitFor(() => expect(carbGlyphs(container)).toHaveLength(2));
  });

  it("opens the parent meal, at its own time, when the offset marker is clicked", async () => {
    const onMarkerClick = vi.fn();
    const { container } = await render(Harness, { carbMarkers: [meal, offset], onMarkerClick });

    await vi.waitFor(() => expect(carbGlyphs(container)).toHaveLength(2));
    carbGlyphs(container)[1].parentElement!.dispatchEvent(
      new MouseEvent("click", { bubbles: true })
    );

    expect(onMarkerClick).toHaveBeenCalledExactlyOnceWith("carbs1", offset.time);
  });

  it("renders every carb marker that has no treatmentId", async () => {
    const { container } = await render(Harness, {
      carbMarkers: [
        { time: minutes(60), carbs: 10 },
        { time: minutes(60), carbs: 20 },
      ],
    });

    await vi.waitFor(() => expect(carbGlyphs(container)).toHaveLength(2));
  });
});

describe("IobCobTrack meal names", () => {
  const names = (container: HTMLElement) =>
    Array.from(container.querySelectorAll("text"))
      .map((t) => t.textContent?.trim())
      .filter((t) => t && !/^\d+g$/.test(t));

  it("words a marker's meal period when it has no food name", async () => {
    const { container } = await render(Harness, {
      carbMarkers: [{ ...meal, mealPeriod: MealPeriod.LateNight }],
    });

    await vi.waitFor(() => expect(names(container)).toContain("Late night"));
  });

  it("draws the food name in place of the meal period", async () => {
    const { container } = await render(Harness, {
      carbMarkers: [{ ...meal, label: "Porridge", mealPeriod: MealPeriod.Breakfast }],
    });

    await vi.waitFor(() => expect(names(container)).toContain("Porridge"));
    expect(names(container)).not.toContain("Breakfast");
  });

  it("draws no name for a marker with neither", async () => {
    const { container } = await render(Harness, { carbMarkers: [meal] });

    await vi.waitFor(() => expect(carbGlyphs(container)).toHaveLength(1));
    expect(names(container).filter((t) => !/^\d+(\.\d+)?$|^IOB\/COB$/.test(t!))).toEqual([]);
  });
});

describe("IobCobTrack Nightscout bubbles", () => {
  const reading = (m: number, sgv: number) => ({ time: minutes(m), sgv, color: "" });
  const glucoseData = [reading(0, 100), reading(55, 120), reading(65, 140), reading(180, 160)];

  const halves = (container: HTMLElement) => ({
    carbs: container.querySelectorAll("path.fill-carbs"),
    carbOutlines: container.querySelectorAll("path.stroke-carbs"),
    insulin: container.querySelectorAll("path.fill-insulin-bolus"),
    insulinOutlines: container.querySelectorAll("path.stroke-insulin-bolus"),
  });
  const labels = (container: HTMLElement) =>
    Array.from(container.querySelectorAll("text")).map((t) => t.textContent?.trim());

  it("draws a meal's carbs and bolus as the two halves of one pie", async () => {
    const { container } = await render(Harness, {
      variant: "nightscout",
      glucoseData,
      carbMarkers: [{ time: minutes(60), carbs: 40, treatmentId: "meal1" }],
      bolusMarkers: [{ time: minutes(60), insulin: 2, treatmentId: "meal1" }],
    });

    await vi.waitFor(() => expect(halves(container).carbs).toHaveLength(1));
    const h = halves(container);
    expect(h.insulin).toHaveLength(1);
    expect(h.carbOutlines).toHaveLength(0);
    expect(h.insulinOutlines).toHaveLength(0);
    expect(labels(container)).toEqual(expect.arrayContaining(["40g", "2U"]));

    // Both halves take the entry's size from its carbs.
    const carbHalf = h.carbs[0].getBoundingClientRect();
    const insulinHalf = h.insulin[0].getBoundingClientRect();
    expect(insulinHalf.width).toBeCloseTo(carbHalf.width, 0);
  });

  it("outlines the missing half of an entry with only one of the two", async () => {
    const { container } = await render(Harness, {
      variant: "nightscout",
      glucoseData,
      carbMarkers: [{ time: minutes(30), carbs: 12, treatmentId: "snack" }],
      bolusMarkers: [{ time: minutes(120), insulin: 0.35, treatmentId: "smb" }],
    });

    await vi.waitFor(() => expect(halves(container).carbs).toHaveLength(1));
    const h = halves(container);
    expect(h.insulinOutlines).toHaveLength(1);
    expect(h.carbOutlines).toHaveLength(1);
    expect(labels(container)).toEqual(expect.arrayContaining(["12g", "0.35U"]));
  });

  it("pins an entry to the reading nearest its time", async () => {
    const { container } = await render(Harness, {
      variant: "nightscout",
      glucoseData,
      carbMarkers: [{ time: minutes(64), carbs: 20, treatmentId: "meal2" }],
    });

    await vi.waitFor(() => expect(halves(container).carbs).toHaveLength(1));
    const group = halves(container).carbs[0].parentElement!;
    const y = Number(/translate\([^,]+,\s*([-\d.]+)\)/.exec(group.getAttribute("transform")!)![1]);
    const nearest = computeNightscoutTrackLayout(300, 400, 1).glucose.axisScale(140);
    expect(y).toBeCloseTo(nearest, 0);
  });

  it("pins an entry after the last reading to that reading", async () => {
    const { container } = await render(Harness, {
      variant: "nightscout",
      glucoseData: [reading(0, 100), reading(55, 120), reading(60, 140)],
      carbMarkers: [{ time: minutes(61), carbs: 20, treatmentId: "meal3" }],
    });

    await vi.waitFor(() => expect(halves(container).carbs).toHaveLength(1));
    const group = halves(container).carbs[0].parentElement!;
    const y = Number(/translate\([^,]+,\s*([-\d.]+)\)/.exec(group.getAttribute("transform")!)![1]);
    expect(y).toBeCloseTo(computeNightscoutTrackLayout(300, 400, 1).glucose.axisScale(140), 0);
  });

  it("opens the entry when its pie is clicked", async () => {
    const onMarkerClick = vi.fn();
    const { container } = await render(Harness, {
      variant: "nightscout",
      glucoseData,
      bolusMarkers: [
        { time: minutes(120), insulin: 1, treatmentId: "upload1", recordId: "bolus1" },
      ],
      onMarkerClick,
    });

    await vi.waitFor(() => expect(halves(container).insulin).toHaveLength(1));
    halves(container).insulin[0].parentElement!.dispatchEvent(
      new MouseEvent("click", { bubbles: true })
    );

    expect(onMarkerClick).toHaveBeenCalledExactlyOnceWith("bolus1", minutes(120));
  });

  it("draws no IOB/COB track", async () => {
    const { container } = await render(Harness, {
      variant: "nightscout",
      glucoseData,
      iobData: [0, 60, 120].map((m) => ({ time: minutes(m), value: 1 })),
    });

    await vi.waitFor(() => expect(container.querySelector("svg")).not.toBeNull());
    expect(labels(container)).not.toContain("IOB/COB");
    expect(container.querySelector("path.fill-iob-basal\\/60")).toBeNull();
  });
});
