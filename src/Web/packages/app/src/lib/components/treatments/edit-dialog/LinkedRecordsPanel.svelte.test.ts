import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, expect, it, vi } from "vitest";
import { GlucoseUnit } from "#lib/api/index.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import LinkedRecordsPanel from "./LinkedRecordsPanel.svelte";

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

it("shows linked insulin in U, and a linked BG check in the unit of the reader", async () => {
  glucoseUnits.current = "mmol";
  const mills = Date.UTC(2026, 2, 1, 8, 30);
  const records: EntryRecord[] = [
    { kind: "bolus", data: { id: "b1", mills, insulin: 4 } },
    { kind: "bgCheck", data: { id: "g1", mills, glucose: 5.5, units: GlucoseUnit.Mmol, mgdl: 99 } },
  ];
  await render(LinkedRecordsPanel, { records, activeRecordId: "b1", onSwitch: vi.fn() });

  await expect.element(page.getByText("4.00U", { exact: true })).toBeVisible();
  await expect.element(page.getByText("5.5 mmol/L", { exact: true })).toBeVisible();
});

it("shows no number for a linked BG check without a value", async () => {
  const mills = Date.UTC(2026, 2, 1, 8, 30);
  const records: EntryRecord[] = [
    { kind: "bolus", data: { id: "b1", mills, insulin: 4 } },
    { kind: "bgCheck", data: { id: "g1", mills, glucose: 0, mgdl: 0 } },
  ];
  await render(LinkedRecordsPanel, { records, activeRecordId: "b1", onSwitch: vi.fn() });

  await expect.element(page.getByText("\u2014", { exact: true })).toBeVisible();
  await expect.element(page.getByText(/mg\/dL/)).not.toBeInTheDocument();
});
