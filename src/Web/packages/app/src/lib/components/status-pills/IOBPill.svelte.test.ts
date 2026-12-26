import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect } from "vitest";
import { page as pageState } from "$app/state";
import { MissingTherapySetting } from "@nocturne/api-client";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import type { IOBPillData } from "#lib/types/status-pills.js";
import IOBPill from "./IOBPill.svelte";

const iobPill = (extra: Partial<IOBPillData> = {}): IOBPillData => ({ display: "1.25U", ...extra });

describe("IOBPill basal IOB", () => {
  it("omits the row when the server has none", async () => {
    await render(IOBPill, { data: iobPill({ source: "Loop" }) });

    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText("Loop")).toBeVisible();
    expect(page.getByText("Basal IOB").elements()).toHaveLength(0);
  });

  it("shows the row, below zero too", async () => {
    await render(IOBPill, { data: iobPill({ basalIob: -0.42 }) });

    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText("Basal IOB")).toBeVisible();
    await expect.element(page.getByText("-0.42U")).toBeVisible();
  });
});

describe("IOBPill with an extended bolus", () => {
  it.each([
    [true, 1],
    [false, 0],
  ])("says that the IOB counts it whole only when it does: %s", async (countedWhole, rows) => {
    await render(IOBPill, {
      data: iobPill({ source: "Calculated", extendedBolusCountedWhole: countedWhole }),
    });

    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText("Calculated")).toBeVisible();
    expect(page.getByText("Extended bolus").elements()).toHaveLength(rows);
    expect(page.getByText(/Counted as given all at once/).elements()).toHaveLength(rows);
  });
});

it("says beside a last bolus too that the IOB counts an extended bolus whole", async () => {
  await render(IOBPill, {
    data: iobPill({
      lastBolus: { mills: Date.now(), insulin: 1.5 },
      extendedBolusCountedWhole: true,
    }),
  });

  await page.getByRole("button", { name: /IOB/ }).click();
  await expect.element(page.getByText("Last bolus")).toBeVisible();
  await expect.element(page.getByText(/Counted as given all at once/)).toBeVisible();
});

describe("IOBPill last bolus time", () => {
  const at = new Date(2026, 0, 15, 14, 30).getTime();
  const withBolus = (): IOBPillData => iobPill({ lastBolus: { mills: at, insulin: 1.5 } });

  afterEach(() => timeFormat.hydrate("12"));

  it("follows the 24-hour preference", async () => {
    timeFormat.hydrate("24");
    await render(IOBPill, { data: withBolus() });

    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText(/@ 14:30/)).toBeVisible();
  });

  it("follows the 12-hour preference", async () => {
    timeFormat.hydrate("12");
    await render(IOBPill, { data: withBolus() });

    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText(/@ 2:30\s?PM/i)).toBeVisible();
  });
});

describe("IOBPill with no insulin action time", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["*"] };
  });
  afterEach(() => {
    pageState.data = {};
  });

  it("gives a reader who cannot set it the reason and no instruction", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "therapy.read"] };
    await render(IOBPill, {
      data: null,
      iobMissingSettings: [MissingTherapySetting.InsulinActionTime],
    });

    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText("No insulin action time")).toBeVisible();
    expect(page.getByText(/Set a rapid-acting insulin/).elements()).toHaveLength(0);
  });

  it("shows no number and gives the reason", async () => {
    const { container } = await render(IOBPill, {
      data: null,
      iobMissingSettings: [MissingTherapySetting.InsulinActionTime],
    });

    await expect.element(page.getByText("--", { exact: true })).toBeVisible();
    expect(container.textContent).not.toMatch(/\d/);
    await page.getByRole("button", { name: /IOB/ }).click();
    await expect.element(page.getByText("No insulin action time")).toBeVisible();
    await expect
      .element(page.getByText(/Set a rapid-acting insulin and its action time in Devices/))
      .toBeVisible();
  });

  it("gives no reason when there is simply no data", async () => {
    await render(IOBPill, { data: null });

    await expect.element(page.getByText("---U")).toBeVisible();
    expect(page.getByRole("button", { name: /IOB/ }).elements()).toHaveLength(0);
    expect(page.getByText("No insulin action time").elements()).toHaveLength(0);
  });

  it("shows a device's own IOB, which does not need an insulin action time", async () => {
    await render(IOBPill, {
      data: iobPill({}),
      iobMissingSettings: [MissingTherapySetting.InsulinActionTime],
    });

    await expect.element(page.getByText("1.25U")).toBeVisible();
  });
});

describe("IOBPill while the boluses have a gap", () => {
  const NOTICE = "Could not load all data.";

  it("says so in place of the last bolus, until a read covers the gap", async () => {
    const view = await render(IOBPill, { data: iobPill({ lastBolus: null }) });

    await page.getByRole("button").click();
    await expect.element(page.getByText("Last bolus")).toBeVisible();
    await expect.element(page.getByText(NOTICE)).toBeVisible();

    await view.rerender({ data: iobPill({ lastBolus: { mills: Date.now(), insulin: 1.5 } }) });

    await expect.element(page.getByText(/1\.5/)).toBeVisible();
    expect(page.getByText(NOTICE).elements()).toHaveLength(0);
  });
});

it("says that the last bolus is loading until the first read lands with none", async () => {
  const view = await render(IOBPill, { data: iobPill({ lastBolus: "pending" }) });

  await page.getByRole("button").click();
  await expect.element(page.getByText("Last bolus")).toBeVisible();
  await expect.element(page.getByText("Loading…")).toBeVisible();

  await view.rerender({ data: iobPill({ lastBolus: undefined, source: "Loop" }) });

  await expect.element(page.getByText("Loop")).toBeVisible();
  expect(page.getByText("Last bolus").elements()).toHaveLength(0);
});
