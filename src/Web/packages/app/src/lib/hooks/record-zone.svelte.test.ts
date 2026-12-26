import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Component } from "svelte";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/apsSnapshots.generated.remote.js", () => ({
  getAll: () => remoteQuery(() => ({ data: [] })),
}));
vi.mock("#lib/api/generated/bolusCalculations.generated.remote.js", () => ({
  getAll: () => remoteQuery(() => ({ data: [] })),
}));
vi.mock("#lib/api/generated/erroneousReadings.generated.remote.js", () => ({
  createMark: vi.fn(),
  updateMark: vi.fn(),
  deleteMark: vi.fn(),
  endOpenExclusion: remoteCommand((input) => endOpen(input)),
  deleteOpenExclusion: vi.fn(),
}));
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  restoreStateSpan: vi.fn(),
}));

import { DataExclusionState, ErroneousEpisodeKind } from "#lib/api/index.js";
import MiniOverviewChart from "#lib/components/dashboard/MiniOverviewChart.svelte";
import ZoomIndicator from "#lib/components/dashboard/glucose-chart/ZoomIndicator.svelte";
import DeliveryInspectionDialog from "#lib/components/dashboard/glucose-chart/dialogs/DeliveryInspectionDialog.svelte";
import GlucoseInspectionDialog from "#lib/components/dashboard/glucose-chart/dialogs/GlucoseInspectionDialog.svelte";
import GlucoseResponseChart from "#lib/components/dashboard/glucose-chart/dialogs/GlucoseResponseChart.svelte";
import PointActionsDialog from "#lib/components/dashboard/glucose-chart/dialogs/PointActionsDialog.svelte";
import TreatmentInspectionDialog from "#lib/components/dashboard/glucose-chart/dialogs/TreatmentInspectionDialog.svelte";
import SelectedRange from "#lib/components/reports/SelectedRange.svelte";
import ErrorDayCard from "#lib/components/reports/erroneous-readings/ErrorDayCard.svelte";
import OpenExclusions from "#lib/components/reports/erroneous-readings/OpenExclusions.svelte";
import LinkedRecordsPanel from "#lib/components/treatments/edit-dialog/LinkedRecordsPanel.svelte";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import RecordZone from "#lib/test-stubs/RecordZone.test-stub.svelte";

const endOpen = vi.fn();

const HOUR = 3_600_000;
/** 02:00 on 15 March in Kathmandu, whose clock reads no other zone's minutes. */
const at = Date.parse("2026-03-14T20:15:00Z");
const ZONE = "Asia/Kathmandu";

const inZone = (component: unknown, props: Record<string, unknown>) =>
  render(RecordZone, {
    component: component as Component<Record<string, unknown>>,
    given: props,
    zone: ZONE,
  });

const thresholds = { veryLow: 54, low: 70, high: 180, veryHigh: 250 };
const readings = Array.from({ length: 13 }, (_, i) => ({
  time: new Date(at + (i - 6) * HOUR),
  sgv: 120,
  color: "green",
}));
const inspected = {
  open: true,
  timestamp: new Date(at),
  glucoseData: [],
  thresholds,
  onClose: () => {},
};

beforeEach(() => {
  timeFormat.current = "24";
  endOpen.mockReset().mockResolvedValue(undefined);
});
afterEach(() => {
  timeFormat.current = "12";
});

describe("under a page that names the zone of its records", () => {
  it("the zoomed period is on its clock", async () => {
    await inZone(ZoomIndicator, {
      isZoomed: true,
      brushXDomain: [new Date(at), new Date(at + HOUR)],
      onResetZoom: () => {},
    });

    await expect.element(page.getByText("02:00 - 03:00")).toBeVisible();
  });

  it("the overview's axis and period are on its clock", async () => {
    const { container } = await inZone(MiniOverviewChart, {
      data: readings,
      fullXDomain: [readings[0].time, readings.at(-1)!.time],
      selectedXDomain: [new Date(at), new Date(at + HOUR)],
      yDomain: [0, 300],
      thresholds,
    });

    await expect.element(page.getByText(/^Mar 15, 02:00 - Mar 15, 03:00$/).first()).toBeVisible();
    await expect
      .poll(() => Array.from(container.querySelectorAll(".lc-axis text"), (t) => t.textContent))
      .toEqual(["21:00", "00:00", "03:00", "06:00"]);
  });

  it("the glucose response's axis has the round times of its clock", async () => {
    const { container } = await inZone(GlucoseResponseChart, {
      glucoseData: readings,
      centerTime: new Date(at),
      thresholds,
    });

    await expect
      .poll(() =>
        Array.from(container.querySelectorAll(".lc-axis text"), (t) => t.textContent).filter((t) =>
          t?.includes(":")
        )
      )
      .toEqual(["21:00", "00:00", "03:00", "06:00"]);
  });

  it.each([
    ["glucose", GlucoseInspectionDialog],
    ["delivery", DeliveryInspectionDialog],
    ["treatment", TreatmentInspectionDialog],
  ])("the %s dialog names its time and date", async (_, dialog) => {
    await inZone(dialog, {
      ...inspected,
      glucoseValue: 120,
      hasGlucoseContext: false,
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });

    await expect.element(page.getByRole("dialog")).toMatchTextContent(/02:00:00 — Mar 15/);
  });

  it.each([
    ["glucose", GlucoseInspectionDialog],
    ["delivery", DeliveryInspectionDialog],
  ])("the %s dialog names the time of the bolus that counts the basal", async (_, dialog) => {
    await inZone(dialog, {
      ...inspected,
      basalRate: 2.5,
      basalCountedByBolus: { insulin: 5, time: new Date(at + HOUR) },
      hasGlucoseContext: false,
      hasDeliveryContext: false,
      hasTreatmentContext: false,
    });

    await expect.element(page.getByText(/The bolus of 5\.00U at 03:00 includes/)).toBeVisible();
  });

  it("the picker of a point names its time and that of each entry", async () => {
    await inZone(PointActionsDialog, {
      open: true,
      timestamp: new Date(at),
      inspectOptions: [],
      bgCheck: null,
      entries: [{ kind: "bolus", data: { id: "b1", mills: at + HOUR, insulin: 1 } }],
      canLog: true,
      onInspect: () => {},
      onEdit: () => {},
      onLog: () => {},
      onClose: () => {},
    });

    const dialog = page.getByRole("dialog");
    await expect.element(dialog).toMatchTextContent(/Mar 15, 02:00/);
    await expect
      .element(dialog.getByRole("button", { name: /1\.00U Insulin · 03:00/ }))
      .toBeVisible();
  });

  it("the linked records of a treatment are on its clock", async () => {
    await inZone(LinkedRecordsPanel, {
      records: [
        { kind: "bolus", data: { id: "b1", mills: at, insulin: 1 } },
        { kind: "carbs", data: { id: "c1", mills: at + HOUR, carbs: 10 } },
      ],
      activeRecordId: "b1",
      onSwitch: () => {},
    });

    await expect.element(page.getByText("Mar 15, 02:00")).toBeVisible();
    await expect.element(page.getByText("Mar 15, 03:00")).toBeVisible();
  });

  it("the period a chart's handles select is on its clock", async () => {
    await inZone(SelectedRange, {
      domain: [new Date(at), new Date(at + HOUR)],
      label: "Period to mark",
      adjustable: true,
    });

    await expect.element(page.getByText("02:00 - 03:00")).toBeVisible();
  });

  it("an episode of a day is on its clock", async () => {
    await inZone(ErrorDayCard, {
      day: {
        date: "2026-03-15",
        fromMills: at - 2 * HOUR,
        toMills: at + 22 * HOUR,
        episodes: [
          {
            kind: ErroneousEpisodeKind.Marked,
            id: "m1",
            startMills: at,
            endMills: at + HOUR,
          },
        ],
        isolatedReadingMills: [],
        invalidReadings: 0,
      },
      expanded: false,
      onExpand: () => {},
    });

    await expect.element(page.getByText("02:00–03:00")).toBeVisible();
  });

  it("the end of a period with no end is shown and read on its clock", async () => {
    await inZone(OpenExclusions, {
      exclusions: [{ id: "open-1", startMills: at, state: DataExclusionState.UserMarked }],
      canChange: true,
      onChanged: () => {},
    });

    await expect
      .element(page.getByText(/^Mar 15, 2026, (02:00|2:00\s?AM) · No end$/))
      .toBeVisible();
    await page.getByRole("button", { name: /^Set an end for the period/ }).click();
    await page.getByLabelText("End of the period").fill("2026-03-15T01:59");
    await expect.element(page.getByText("The end must be after the start.")).toBeVisible();
    await page.getByLabelText("End of the period").fill("2026-03-15T03:00");
    await page.getByRole("button", { name: "Save" }).click();

    expect(endOpen).toHaveBeenCalledExactlyOnceWith({
      id: "open-1",
      request: { endMills: at + HOUR },
    });
  });
});
