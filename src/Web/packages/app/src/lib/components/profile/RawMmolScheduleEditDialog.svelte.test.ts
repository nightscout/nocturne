import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { RawMmolReason, RawMmolScheduleKind, type RawMmolSchedule } from "@nocturne/api-client";

const saved = vi.hoisted(() => ({ sensitivity: [] as unknown[], target: [] as unknown[] }));

vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  getTargetRangeScheduleById: () =>
    remoteQuery(() => ({
      id: "t1",
      entries: [{ time: "00:00", timeAsSeconds: 0, low: 5, high: 5.5 }],
    })),
  getSensitivityScheduleById: () =>
    remoteQuery(() => ({
      id: "s1",
      entries: [
        { time: "00:00", timeAsSeconds: 0, value: 3.5 },
        { time: "06:00", timeAsSeconds: 21600, value: 2.7 },
      ],
    })),
  updateTargetRangeSchedule: (args: unknown) => {
    saved.target.push(args);
    return Promise.resolve();
  },
  updateSensitivitySchedule: (args: unknown) => {
    saved.sensitivity.push(args);
    return Promise.resolve();
  },
}));

import RawMmolScheduleEditDialog from "./RawMmolScheduleEditDialog.svelte";
import { renderDialog } from "#lib/test-utils/overlay-focus.js";

const isf: RawMmolSchedule = {
  kind: RawMmolScheduleKind.Sensitivity,
  id: "s1",
  profileName: "Weekend@@@@@1700000000000",
  displayName: "Weekend",
  reason: RawMmolReason.IsfMayBeMmol,
  canDismiss: true,
  entries: [{ time: "00:00", value: 3.5 }],
};

const target: RawMmolSchedule = {
  kind: RawMmolScheduleKind.TargetRange,
  id: "t1",
  profileName: "Weekday@@@@@1700000000000",
  displayName: "Weekday",
  reason: RawMmolReason.TargetInMmolBand,
  canDismiss: false,
  entries: [{ time: "00:00", low: 5, high: 5.5 }],
};

describe("RawMmolScheduleEditDialog", () => {
  beforeEach(async () => {
    await page.viewport(1000, 800);
    saved.sensitivity.length = 0;
    saved.target.length = 0;
    glucoseUnits.current = "mmol";
  });

  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("shows the stored values in the stored unit for a mmol display tenant", async () => {
    await render(RawMmolScheduleEditDialog, { item: isf, open: true });

    await expect
      .element(page.getByRole("heading", { name: "Correct the values of Weekend", exact: true }))
      .toBeVisible();
    await expect.element(page.getByText("mg/dL/U").first()).toBeVisible();
    await expect.element(page.getByRole("spinbutton").first()).toHaveValue(3.5);
    await expect.element(page.getByRole("spinbutton").nth(1)).toHaveValue(2.7);
  });

  it("sends an unedited block back exactly as stored", async () => {
    await render(RawMmolScheduleEditDialog, { item: isf, open: true });

    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(saved.sensitivity).toHaveLength(1));
    const { id, request } = saved.sensitivity[0] as {
      id: string;
      request: { entries: { value: number }[] };
    };
    expect(id).toBe("s1");
    expect(request.entries.map((e) => e.value)).toEqual([3.5, 2.7]);
  });

  it("sends unedited target blocks back exactly as stored", async () => {
    await render(RawMmolScheduleEditDialog, { item: target, open: true });

    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(saved.target).toHaveLength(1));
    const { request } = saved.target[0] as {
      request: { entries: { low: number; high: number }[] };
    };
    expect(request.entries.map((e) => [e.low, e.high])).toEqual([[5, 5.5]]);
  });

  const field = (name: string) => page.getByRole("spinbutton", { name });
  const save = () => page.getByRole("button", { name: "Save" });

  async function type(name: string, value: string) {
    await userEvent.fill(field(name), value);
    await userEvent.tab();
  }

  it("asks for a target in mg/dL and sends the values that were typed", async () => {
    await renderDialog(RawMmolScheduleEditDialog, { item: target, open: true });
    await expect.element(page.getByText("Low and high (mg/dL)")).toBeVisible();
    expect(page.getByText("mmol/L", { exact: true }).elements()).toHaveLength(0);

    await type("Low from 00:00", "90");
    await type("High from 00:00", "126");
    await save().click();

    await expect
      .poll(() => saved.target)
      .toEqual([
        {
          id: "t1",
          request: {
            id: "t1",
            entries: [{ time: "00:00", timeAsSeconds: 0, low: 90, high: 126 }],
          },
        },
      ]);
  });

  it("sends each typed sensitivity with the start of its own block", async () => {
    await renderDialog(RawMmolScheduleEditDialog, { item: isf, open: true });

    await type("Insulin sensitivity (ISF) from 00:00", "63");
    await type("Insulin sensitivity (ISF) from 06:00", "48.6");
    await save().click();

    await expect
      .poll(() => saved.sensitivity)
      .toEqual([
        {
          id: "s1",
          request: {
            id: "s1",
            entries: [
              { time: "00:00", timeAsSeconds: 0, value: 63 },
              { time: "06:00", timeAsSeconds: 21_600, value: 48.6 },
            ],
          },
        },
      ]);
  });

  it.each([
    ["a low above its high", "126", "90", "Each low target must not be above its high target."],
    ["a low with no high", "90", "", "Low and high targets must be greater than zero."],
    ["a high with no low", "", "126", "Low and high targets must be greater than zero."],
  ])("refuses a target with %s", async (_, low, high, reason) => {
    await renderDialog(RawMmolScheduleEditDialog, { item: target, open: true });

    await type("Low from 00:00", low);
    await type("High from 00:00", high);

    await expect.element(page.getByText(reason)).toBeVisible();
    await expect.element(save()).toBeDisabled();
  });

  it("refuses two blocks with the same start", async () => {
    await renderDialog(RawMmolScheduleEditDialog, { item: isf, open: true });

    const added = page.getByRole("spinbutton", { name: "Insulin sensitivity (ISF) from 12:00" });
    for (const index of [0, 1]) {
      await page.getByRole("button", { name: "Add time block" }).click();
      await userEvent.fill(added.nth(index), "54");
      await userEvent.tab();
    }

    await expect.element(page.getByText("Time blocks must have unique start times.")).toBeVisible();
    await expect.element(save()).toBeDisabled();
  });
});
