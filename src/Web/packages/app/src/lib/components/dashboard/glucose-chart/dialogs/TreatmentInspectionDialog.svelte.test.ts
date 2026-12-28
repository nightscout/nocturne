import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";
import type { EntryRecord } from "#lib/constants/entry-categories.js";

const calculations = vi.hoisted(() => vi.fn());
const snapshots = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/bolusCalculations.generated.remote.js", () => ({
  getAll: calculations,
}));
vi.mock("#lib/api/generated/apsSnapshots.generated.remote.js", () => ({ getAll: snapshots }));

import TreatmentInspectionDialog from "./TreatmentInspectionDialog.svelte";

const timestamp = new Date("2026-01-01T12:00:00Z");
const mills = timestamp.getTime();

const open = async (entry: EntryRecord, props: { bolusInsulin?: number } = {}) => {
  await render(TreatmentInspectionDialog, {
    open: true,
    timestamp,
    entry,
    onClose: () => {},
    ...props,
  });
  return page.getByRole("dialog");
};

describe("TreatmentInspectionDialog for one entry", () => {
  beforeEach(() => {
    calculations
      .mockReset()
      .mockReturnValue(remoteQuery(() => ({ data: [{ bloodGlucoseInput: 220 }] })));
    snapshots.mockReset().mockReturnValue(remoteQuery(() => ({ data: [] })));
  });

  it.each<[EntryRecord, RegExp]>([
    [{ kind: "bolus", data: { id: "b1", mills, insulin: 4 } }, /^\s*4\.00U\s*$/],
    [{ kind: "carbs", data: { id: "c1", mills, carbs: 45 } }, /^\s*45g carbs\s*$/],
  ])("has the amount of a $kind entry", async (entry, heading) => {
    const dialog = await open(entry);

    await expect.element(dialog.getByRole("heading")).toMatchTextContent(heading);
  });

  it.each<[string, EntryRecord]>([
    [
      "a bolus that names it",
      { kind: "bolus", data: { insulin: 4, bolusCalculationId: "own", correlationId: "other" } },
    ],
    ["carbs of its group", { kind: "carbs", data: { carbs: 45, correlationId: "meal" } }],
  ])("has the calculation of %s, not a later one near it", async (_, entry) => {
    const other = { id: "other", correlationId: "other", insulinProgrammed: 5 };
    const own = { id: "own", correlationId: "meal", insulinProgrammed: 4 };
    calculations.mockReturnValue(remoteQuery(() => ({ data: [other, own] })));

    const dialog = await open(entry);

    await expect.element(dialog).toMatchTextContent(/Programmed\s*4\.00 U/);
  });

  it("has no calculation for a dose when the only one near it is not its own", async () => {
    const dialog = await open({ kind: "bolus", data: { id: "b1", mills, insulin: 1.5 } });

    await vi.waitFor(() => expect(calculations).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(dialog.getByText("Decision audit").elements()).toHaveLength(0);
  });

  it("has the whole text of a note and its source, and no calculation of a dose near it", async () => {
    const text = "Pizza, eaten late and slowly, after a long walk with the dog in the rain";
    const dialog = await open({ kind: "note", data: { id: "n1", mills, text, device: "a-pump" } });

    await expect.element(dialog.getByRole("heading")).toMatchTextContent(/^\s*Notes?\s*$/);
    await expect.element(dialog.getByText(text)).toBeVisible();
    await expect.element(dialog).toMatchTextContent(/Source\s*A Pump/);
    expect(calculations).not.toHaveBeenCalled();
  });

  it("draws no chart, and reads no forecast for one, without readings", async () => {
    const dialog = await open({ kind: "bolus", data: { id: "b1", mills, insulin: 4 } });

    await expect.element(dialog.getByRole("heading")).toBeVisible();
    expect(dialog.element().querySelector(".lc-root-container, figure")).toBeNull();
    expect(snapshots).not.toHaveBeenCalled();
  });
});
