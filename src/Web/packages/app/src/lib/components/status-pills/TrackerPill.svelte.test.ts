import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import type { SensorReadings } from "#lib/stores/realtime-store.svelte.js";
import {
  TrackerCategory,
  type TrackerDefinitionDto,
  type TrackerInstanceDto,
} from "@nocturne/api-client";
import TrackerPill from "./TrackerPill.svelte";

const HOUR = 3600_000;
const now = Date.UTC(2026, 9, 25, 12, 0, 0);

const DEFINITION: TrackerDefinitionDto = {
  id: "def",
  name: "Infusion Site",
  category: TrackerCategory.Cannula,
  lifespanHours: 72,
};

/** A run started `hoursAgo` before `now`, whose read-time age is deliberately stale. */
const run = (hoursAgo: number): TrackerInstanceDto => ({
  id: "run",
  definitionId: "def",
  definitionName: "Infusion Site",
  startedAt: new Date(now - hoursAgo * HOUR).toISOString(),
  ageHours: 1,
});

const pill = () => page.getByRole("button", { name: /Infusion Site/ });
const popover = () => page.getByTestId("tracker-pill-popover");

function progress(container: HTMLElement): string | undefined {
  return (
    container
      .querySelector<HTMLElement>("[aria-hidden='true'][style]")
      ?.style.getPropertyValue("--progress") ?? undefined
  );
}

describe("TrackerPill", () => {
  it("ages on the clock it is given", async () => {
    const screen = await render(TrackerPill, { instance: run(30), definition: DEFINITION, now });
    await expect.element(pill()).toMatchTextContent("1d 6h");

    await screen.rerender({ instance: run(30), definition: DEFINITION, now: now + 4 * HOUR });

    await expect.element(pill()).toMatchTextContent("1d 10h");
  });

  it("moves the time remaining and the progress bar with the clock", async () => {
    const screen = await render(TrackerPill, { instance: run(36), definition: DEFINITION, now });
    expect(progress(screen.container)).toBe("0.5");

    await screen.rerender({ instance: run(36), definition: DEFINITION, now: now + 18 * HOUR });
    await pill().click();

    await expect.element(popover().getByText("18h", { exact: true })).toBeVisible();
    expect(progress(screen.container)).toBe("0.75");
  });

  it("caps the progress bar and shows overdue past the lifespan", async () => {
    const screen = await render(TrackerPill, { instance: run(80), definition: DEFINITION, now });

    await pill().click();

    await expect.element(popover().getByText("Overdue")).toBeVisible();
    expect(progress(screen.container)).toBe("1");
  });

  it("counts an age of zero as an age", async () => {
    await render(TrackerPill, { instance: run(0), definition: DEFINITION, now });

    await pill().click();

    await expect.element(popover().getByText("3 days")).toBeVisible();
    await expect.element(popover().getByText("Unknown")).not.toBeInTheDocument();
    await expect.element(popover().getByText("3d", { exact: true })).toBeVisible();
  });

  describe("the sensor's own readings", () => {
    const MINUTE = 60_000;
    const SENSOR: TrackerDefinitionDto = {
      ...DEFINITION,
      category: TrackerCategory.Sensor,
      lifespanHours: 168,
    };
    const readings: SensorReadings = {
      transmitterBatteryPercent: 71,
      transmitterBatteryMills: now - 10 * MINUTE,
      lifeLeftMinutes: 104 * 60,
      lifeLeftMills: now - 10 * MINUTE,
    };
    const row = (label: string) => popover().getByText(label, { exact: true });
    const open = async (sensorReadings?: SensorReadings, definition = SENSOR) => {
      await render(TrackerPill, { instance: run(30), definition, now, sensorReadings });
      await pill().click();
      await expect.element(popover().getByText("Running time")).toBeVisible();
    };

    it("stand beside the tracker's own time left", async () => {
      await open(readings);

      await expect.element(row("Reported by the sensor")).toBeVisible();
      await expect.element(row("4d 8h left")).toBeVisible();
      await expect.element(row("Transmitter battery")).toBeVisible();
      await expect.element(row("71%")).toBeVisible();
      await expect.element(row("5d 18h")).toBeVisible();
    });

    it("show each its own age once it is older than ten minutes", async () => {
      await open({
        ...readings,
        transmitterBatteryMills: now - 72 * HOUR,
        lifeLeftMills: now - 11 * MINUTE,
      });

      await expect.element(row("71% · 3d ago")).toBeVisible();
      await expect.element(row("4d 8h left · 11m ago")).toBeVisible();
    });

    it("count zero as a reading", async () => {
      await open({ ...readings, transmitterBatteryPercent: 0, lifeLeftMinutes: 0 });

      await expect.element(row("0%")).toBeVisible();
      await expect.element(row("0m left")).toBeVisible();
    });

    it("leave out one that was never reported", async () => {
      await open({ ...readings, lifeLeftMinutes: null, lifeLeftMills: null });

      await expect.element(row("71%")).toBeVisible();
      await expect.element(row("Reported by the sensor")).not.toBeInTheDocument();
    });

    it("do not show on another tracker", async () => {
      await open(readings, DEFINITION);

      await expect.element(row("Transmitter battery")).not.toBeInTheDocument();
      await expect.element(row("Reported by the sensor")).not.toBeInTheDocument();
    });
  });
});
