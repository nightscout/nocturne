import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  LegacyConsumableKind,
  TimeZoneUnavailableReason,
  type DeviceRenewalInterval,
} from "#lib/api/index.js";
import {
  deferredQuery,
  remoteQuery,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";
import { decodePackingEntries } from "./packing-link.js";

const goto = vi.hoisted(() => vi.fn());

interface Hints {
  avgTdd: number | null;
  completeDays: number;
  doseHistoryFailed: boolean;
  timeZoneUnavailableReason: TimeZoneUnavailableReason | null;
  renewalIntervals: DeviceRenewalInterval[];
}

const DOSE_HISTORY: Hints = {
  avgTdd: 40,
  completeDays: 9,
  doseHistoryFailed: false,
  timeZoneUnavailableReason: null,
  renewalIntervals: [],
};
const NO_DOSE_HISTORY: Hints = { ...DOSE_HISTORY, avgTdd: null, completeDays: 0 };
let hintsQuery: RemoteQueryStub<Hints>;

function answer(hints: Hints) {
  hintsQuery = remoteQuery(() => hints);
}

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

vi.mock("./packing.remote", () => ({
  getPackingHints: () => hintsQuery,
}));

import PackingCalculatorPage from "./+page.svelte";

async function packedEntries() {
  await page.getByRole("button", { name: "Generate packing list" }).click();
  const url = new URL(String(goto.mock.lastCall?.[0]), "http://localhost");
  return decodePackingEntries(url.searchParams.get("d"));
}

describe("packing calculator page", () => {
  beforeEach(() => {
    goto.mockReset();
    answer(DOSE_HISTORY);
  });

  it("says from how many complete days the average comes, and packs by it", async () => {
    render(PackingCalculatorPage, {});

    await expect.element(page.getByText("This average uses 9 complete days")).toBeVisible();
    // 40 u for 7 days with half as much again to spare is 420 u, in containers of 300 u.
    await expect.element(page.getByText("600u total")).toBeVisible();
  });

  it("packs by the number entered in place of the average, and by the average when it is cleared", async () => {
    render(PackingCalculatorPage, {});

    const dose = page.getByLabelText("Average total daily dose");
    await dose.fill("80");
    await expect.element(page.getByText("900u total")).toBeVisible();

    await dose.fill("");
    await expect.element(page.getByText("600u total")).toBeVisible();
  });

  it("makes no list until the dose history is read", async () => {
    const pending = deferredQuery<Hints>();
    hintsQuery = pending.query;
    render(PackingCalculatorPage, {});

    const generate = page.getByRole("button", { name: "Generate packing list" });
    await expect.element(generate).toBeDisabled();
    await expect.element(page.getByText("Wait until your dose history loads.")).toBeVisible();

    pending.settle(DOSE_HISTORY);

    await expect.element(generate).toBeEnabled();
    expect((await packedEntries()).map((entry) => entry.i)).toContain("rapid-pens");
  });

  it("says that the time zone is missing, not that there is no dose history", async () => {
    answer({
      ...NO_DOSE_HISTORY,
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    });
    render(PackingCalculatorPage, {});

    await expect.element(page.getByText(/do not have a time zone/)).toBeVisible();
    await expect
      .element(page.getByText("There is no dose history for a complete day"))
      .not.toBeInTheDocument();
    await expect.element(page.getByLabelText("Average total daily dose")).toBeVisible();
  });

  it("asks for the dose when no day is complete, and packs insulin by the number entered", async () => {
    answer(NO_DOSE_HISTORY);
    render(PackingCalculatorPage, {});

    await expect
      .element(page.getByText("There is no dose history for a complete day"))
      .toBeVisible();
    const dose = page.getByLabelText("Average total daily dose");
    await expect.element(dose).toHaveValue(null);
    await expect.element(page.getByText("0u")).not.toBeInTheDocument();
    expect((await packedEntries()).map((entry) => entry.i)).not.toContain("rapid-pens");

    await dose.fill("40");

    await expect.element(page.getByText("600u total")).toBeVisible();
    expect(await packedEntries()).toContainEqual(
      expect.objectContaining({ i: "rapid-pens", q: 2 })
    );
  });

  it("says that the dose history could not be read, not that there is none", async () => {
    answer({ ...NO_DOSE_HISTORY, doseHistoryFailed: true });
    render(PackingCalculatorPage, {});

    await expect.element(page.getByText("Could not read your dose history.")).toBeVisible();
    await expect
      .element(page.getByText("There is no dose history for a complete day"))
      .not.toBeInTheDocument();
    await expect.element(page.getByLabelText("Average total daily dose")).toBeVisible();
  });

  it("makes a link that names each supply by its id and holds no label text", async () => {
    render(PackingCalculatorPage, {});

    const generate = page.getByRole("button", { name: "Generate packing list" });
    await expect.element(generate).toBeEnabled();
    await generate.click();

    expect(goto).toHaveBeenCalledOnce();
    const url = new URL(String(goto.mock.calls[0][0]), "http://localhost");
    const entries = decodePackingEntries(url.searchParams.get("d"));
    expect(entries.length).toBeGreaterThan(0);
    for (const entry of entries) {
      expect(entry.l).toBeUndefined();
      expect(entry.i).toMatch(/^[a-z]+(-[a-z]+)*$/);
    }
    expect(entries.map((entry) => entry.c)).toContain("insulin");
    expect(entries.map((entry) => entry.i)).toContain("rapid-pens");
  });

  it("packs by the average change interval of each kind, and by the default where there is none", async () => {
    answer({
      ...DOSE_HISTORY,
      renewalIntervals: [
        { renewal: LegacyConsumableKind.Site, averageDays: 1.96, intervalCount: 40 },
        { renewal: LegacyConsumableKind.Sensor, averageDays: undefined, intervalCount: 0 },
      ],
    });
    render(PackingCalculatorPage, {});

    // Infusion sets and cannulas both follow the site.
    await expect
      .poll(() => page.getByText("Your average change interval is 2 days").elements().length)
      .toBe(2);
    expect(page.getByText("Your average change interval is").elements()).toHaveLength(2);

    // 7 days: a site every 2 days is 4 and 1 spare, a sensor every 10 days (the default) is 1 and 1 spare.
    const entries = await packedEntries();
    expect(entries).toContainEqual(expect.objectContaining({ i: "infusion-sets", q: 5 }));
    expect(entries).toContainEqual(expect.objectContaining({ i: "cannulas", q: 5 }));
    expect(entries).toContainEqual(expect.objectContaining({ i: "sensors", q: 2 }));
  });
});
