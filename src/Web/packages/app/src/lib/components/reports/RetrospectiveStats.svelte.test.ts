import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { Direction, MissingTherapySetting } from "@nocturne/api-client";

let reportedDirection: string | undefined;
let reportedError: unknown;
let reportedDelta = 4;
let reportedIob:
  | {
      total?: number | null;
      bolus?: number | null;
      basal?: number | null;
      extendedBolusCountedWhole?: boolean;
    }
  | undefined;
let reportedIobMissingSettings: MissingTherapySetting[] | undefined;
let reportedCob: { total?: number | null } | undefined = { total: 12 };
let reportedCobMissingSettings: MissingTherapySetting[] | undefined;

vi.mock("#lib/api/generated/retrospectives.generated.remote.js", () => ({
  getRetrospectiveData: () =>
    remoteQuery(
      () =>
        reportedError
          ? undefined
          : {
              time: 0,
              glucose: { value: 120, direction: reportedDirection, delta: reportedDelta },
              iob: reportedIob,
              iobMissingSettings: reportedIobMissingSettings,
              cob: reportedCob,
              cobMissingSettings: reportedCobMissingSettings,
            },
      { error: () => reportedError, refresh: () => {} }
    ),
}));

import RetrospectiveStats from "./RetrospectiveStats.svelte";

async function renderWithDirection(direction: string | undefined, delta = 4) {
  reportedDirection = direction;
  reportedDelta = delta;
  reportedError = undefined;
  await render(RetrospectiveStats, { props: { time: 0 } });
}

describe("RetrospectiveStats", () => {
  it("shows the reason a rejected query gave", async () => {
    // A rejected remote function is SvelteKit's `HttpError`: a plain
    // `{ status, body }` with no `Error` in its prototype chain.
    reportedError = {
      status: 400,
      body: { message: "That timestamp is before this tenant had data." },
    };

    await render(RetrospectiveStats, { props: { time: 0 } });

    await expect
      .element(page.getByText("That timestamp is before this tenant had data."))
      .toBeVisible();
  });

  it.each([
    [-12, "-12"],
    [4, "+4"],
  ])("shows a delta of %d with its sign", async (delta, shown) => {
    await renderWithDirection(Direction.Flat, delta);

    await expect.element(page.getByText(shown, { exact: true })).toBeVisible();
  });

  async function iobTileOfUnknownIob(iobMissingSettings: MissingTherapySetting[] | undefined) {
    reportedIob = { total: null, bolus: null, basal: null };
    reportedIobMissingSettings = iobMissingSettings;
    reportedDirection = Direction.Flat;
    reportedError = undefined;
    const { container } = await render(RetrospectiveStats, { props: { time: 0 } });
    reportedIob = undefined;
    reportedIobMissingSettings = undefined;

    await expect.element(page.getByText("IOB", { exact: true })).toBeVisible();
    return [...container.querySelectorAll("span")]
      .find((span) => span.textContent === "IOB")
      ?.closest("div.flex-col");
  }

  it("shows no number for an unknown IOB, never 0", async () => {
    const iobTile = await iobTileOfUnknownIob(undefined);

    expect(iobTile?.textContent).toContain("No data");
    expect(iobTile?.textContent).not.toMatch(/\d/);
  });

  it("says why the IOB is unknown when the server says no insulin action time is set", async () => {
    const iobTile = await iobTileOfUnknownIob([MissingTherapySetting.InsulinActionTime]);

    expect(iobTile?.textContent).toContain("No insulin action time");
    expect(iobTile?.textContent).not.toContain("No data");
    expect(iobTile?.textContent).not.toMatch(/\d/);
  });

  it.each([true, false])(
    "says that the IOB counts an extended bolus whole only when it does: %s",
    async (countedWhole) => {
      reportedIob = { total: 5.53, bolus: 5.53, extendedBolusCountedWhole: countedWhole };
      reportedDirection = Direction.Flat;
      reportedError = undefined;
      const { container } = await render(RetrospectiveStats, { props: { time: 0 } });
      reportedIob = undefined;

      await expect.element(page.getByText("5.53")).toBeVisible();
      expect(container.textContent?.includes("Counted as given all at once")).toBe(countedWhole);
    }
  );

  async function cobTileOfUnknownCob(missing: MissingTherapySetting[] | undefined) {
    reportedCob = undefined;
    reportedCobMissingSettings = missing;
    reportedDirection = Direction.Flat;
    reportedError = undefined;
    const { container } = await render(RetrospectiveStats, { props: { time: 0 } });
    reportedCob = { total: 12 };
    reportedCobMissingSettings = undefined;

    await expect.element(page.getByText("COB", { exact: true })).toBeVisible();
    return [...container.querySelectorAll("span")]
      .find((span) => span.textContent === "COB")
      ?.closest("div.flex-col");
  }

  it("shows no number for an unknown COB, never 0", async () => {
    const cobTile = await cobTileOfUnknownCob(undefined);

    expect(cobTile?.textContent).toContain("No data");
    expect(cobTile?.textContent).not.toMatch(/\d/);
  });

  it("names every setting an unknown COB lacked", async () => {
    const cobTile = await cobTileOfUnknownCob([
      MissingTherapySetting.InsulinActionTime,
      MissingTherapySetting.CarbRatio,
      MissingTherapySetting.AbsorptionRate,
    ]);

    expect(cobTile?.textContent).toContain(
      "No insulin action time; No carb ratio; No carbs absorbed per hour"
    );
    expect(cobTile?.textContent).not.toContain("No data");
    expect(cobTile?.textContent).not.toMatch(/\d/);
  });

  it("labels a reported trend", async () => {
    await renderWithDirection(Direction.Flat);

    await expect.element(page.getByLabelText("stable")).toBeVisible();
  });

  it.each([
    [Direction.NONE, "unknown"],
    [Direction.NotComputable, "unknown"],
    [Direction.RateOutOfRange, "changing too fast to measure"],
    [Direction.CgmError, "sensor error"],
    [undefined, "unknown"],
  ])("does not render %s as the stable trend", async (direction, label) => {
    await renderWithDirection(direction);

    await expect.element(page.getByLabelText(label)).toBeVisible();
    expect(page.getByLabelText("stable").elements()).toHaveLength(0);
  });
});
