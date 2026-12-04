import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { Direction } from "@nocturne/api-client";

let reportedDirection: string | undefined;
let reportedError: unknown;
let reportedDelta = 4;
let reportedIob:
  | { total?: number | null; bolus?: number | null; basal?: number | null }
  | undefined;
let reportedNoInsulinActionTime: boolean | undefined;

vi.mock("#lib/api/generated/retrospectives.generated.remote.js", () => ({
  getRetrospectiveData: () => ({
    current: reportedError
      ? undefined
      : {
          time: 0,
          glucose: { value: 120, direction: reportedDirection, delta: reportedDelta },
          iob: reportedIob,
          noInsulinActionTime: reportedNoInsulinActionTime,
          cob: { total: 12 },
        },
    error: reportedError,
    refresh: () => {},
  }),
}));

import RetrospectiveStats from "./RetrospectiveStats.svelte";

function renderWithDirection(direction: string | undefined, delta = 4) {
  reportedDirection = direction;
  reportedDelta = delta;
  reportedError = undefined;
  render(RetrospectiveStats, { props: { time: 0 } });
}

describe("RetrospectiveStats", () => {
  it("shows the reason a rejected query gave", async () => {
    // A rejected remote function is SvelteKit's `HttpError`: a plain
    // `{ status, body }` with no `Error` in its prototype chain.
    reportedError = {
      status: 400,
      body: { message: "That timestamp is before this tenant had data." },
    };

    render(RetrospectiveStats, { props: { time: 0 } });

    await expect
      .element(
        page.getByText("That timestamp is before this tenant had data.")
      )
      .toBeVisible();
  });

  it.each([
    [-12, "-12"],
    [4, "+4"],
  ])("shows a delta of %d with its sign", async (delta, shown) => {
    renderWithDirection(Direction.Flat, delta);

    await expect.element(page.getByText(shown, { exact: true })).toBeVisible();
  });

  async function iobTileOfUnknownIob(noInsulinActionTime: boolean | undefined) {
    reportedIob = { total: null, bolus: null, basal: null };
    reportedNoInsulinActionTime = noInsulinActionTime;
    reportedDirection = Direction.Flat;
    reportedError = undefined;
    const { container } = render(RetrospectiveStats, { props: { time: 0 } });
    reportedIob = undefined;
    reportedNoInsulinActionTime = undefined;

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
    const iobTile = await iobTileOfUnknownIob(true);

    expect(iobTile?.textContent).toContain("No insulin action time");
    expect(iobTile?.textContent).not.toContain("No data");
    expect(iobTile?.textContent).not.toMatch(/\d/);
  });

  it("labels a reported trend", async () => {
    renderWithDirection(Direction.Flat);

    await expect.element(page.getByLabelText("stable")).toBeVisible();
  });

  it.each([
    [Direction.NONE, "unknown"],
    [Direction.NotComputable, "unknown"],
    [Direction.RateOutOfRange, "out of range"],
    [Direction.CgmError, "sensor error"],
    [undefined, "unknown"],
  ])("does not render %s as the stable trend", async (direction, label) => {
    renderWithDirection(direction);

    await expect.element(page.getByLabelText(label)).toBeVisible();
    expect(page.getByLabelText("stable").elements()).toHaveLength(0);
  });
});
