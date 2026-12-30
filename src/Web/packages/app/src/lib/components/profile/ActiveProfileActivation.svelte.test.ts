import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, afterEach, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";

let status_current: unknown;
let renew_args: unknown[];
let end_args: unknown[];
const refresh = vi.hoisted(() => vi.fn());

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  getActivationStatus: () => remoteQuery(() => status_current, { refresh: () => refresh() }),
  renewActivation: (id: unknown) => {
    renew_args.push(id);
    return Promise.resolve({});
  },
  endActivation: (id: unknown) => {
    end_args.push(id);
    return Promise.resolve({});
  },
}));

import ActiveProfileActivation from "./ActiveProfileActivation.svelte";
import { words } from "#lib/test-utils/words.js";

const recorded = {
  id: "11111111-1111-1111-1111-111111111111",
  baseProfileName: "Rhys@@@@@1700000000000",
  displayName: "Rhys",
  percentage: 110,
  timeshiftHours: 1,
  origin: "User",
  phase: "Requested",
  dataSource: "manual",
  enteredBy: "Rhys G",
  startMills: Date.now() - 60_000,
};

const reported = {
  id: "22222222-2222-2222-2222-222222222222",
  baseProfileName: "Pump",
  displayName: "Pump",
  percentage: 100,
  timeshiftHours: 0,
  origin: "Uploader",
  phase: "Effective",
  app: "AAPS",
  startMills: Date.now() - 3_600_000,
};

describe("ActiveProfileActivation", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    renew_args = [];
    end_args = [];
    refresh.mockReset();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("shows who recorded the switch in force and ends it", async () => {
    status_current = {
      active: recorded,
      recorded,
      recordedSwitchesApply: true,
      recordedProfileChanged: false,
    };
    await render(ActiveProfileActivation);

    await expect.element(page.getByText("Recorded by Rhys G")).toBeVisible();
    await expect.element(page.getByText("110%")).toBeVisible();
    await expect.element(page.getByText("+1h")).toBeVisible();
    await expect.element(page.getByText("+1 h: your 06:00 settings start at 07:00")).toBeVisible();
    expect(page.getByRole("button", { name: "Switch again" }).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "End switch" }).click();
    await expect.poll(() => end_args).toEqual([recorded.id]);
  });

  it.each([
    [-7, "-7 h: your 06:00 settings start at 23:00"],
    [1.5, "+1 h: your 06:00 settings start at 07:00"],
  ])("states when the 06:00 settings start under a shift of %s h", async (timeshiftHours, hint) => {
    status_current = { active: { ...recorded, timeshiftHours }, recordedSwitchesApply: true };
    await render(ActiveProfileActivation);

    await expect.element(page.getByText(hint)).toBeVisible();
  });

  it.each([0, 0.5])(
    "states no start for a shift of %s h, which moves no setting",
    async (timeshiftHours) => {
      status_current = { active: { ...recorded, timeshiftHours }, recordedSwitchesApply: true };
      await render(ActiveProfileActivation);

      await expect.element(page.getByText("Recorded by Rhys G")).toBeVisible();
      expect(page.getByText(/06:00 settings/).elements()).toHaveLength(0);
    }
  );

  it("shows a percentage below 100, a shift back and the end of a temporary switch", async () => {
    status_current = {
      active: {
        ...reported,
        percentage: 80,
        timeshiftHours: -2,
        startMills: new Date(2026, 0, 10, 14, 0).getTime(),
        endMills: new Date(2026, 0, 10, 15, 30).getTime(),
      },
      recordedSwitchesApply: true,
    };
    await render(ActiveProfileActivation);

    await expect.element(page.getByText("80%", { exact: true })).toBeVisible();
    await expect.element(page.getByText("-2h", { exact: true })).toBeVisible();
    await expect.element(page.getByText(/Until Jan 10, 03:30 PM/)).toBeVisible();
  });

  it("asks again one second after the switch it shows has ended", async () => {
    const now = new Date(2026, 0, 10, 14, 0).getTime();
    vi.useFakeTimers({ now, toFake: ["setTimeout", "clearTimeout", "Date"] });
    status_current = {
      active: { ...reported, endMills: now + 30 * 60_000 },
      recordedSwitchesApply: true,
    };
    await render(ActiveProfileActivation);
    await expect.element(page.getByText("Pump")).toBeVisible();

    vi.advanceTimersByTime(30 * 60_000);
    expect(refresh).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1000);
    expect(refresh).toHaveBeenCalledOnce();
  });

  it("says the recorded switch is not followed while an AID system reports", async () => {
    status_current = {
      active: reported,
      reported,
      recorded,
      recordedSwitchesApply: false,
      recordedProfileChanged: false,
    };
    await render(ActiveProfileActivation);

    await expect.element(page.getByText("Uploaded by AAPS", { exact: false })).toBeVisible();
    await expect
      .element(page.getByText(words("Nocturne's calculations follow the profile AAPS reports")))
      .toBeVisible();
  });

  it("offers to switch again when the profile has changed since", async () => {
    status_current = {
      active: recorded,
      recorded,
      recordedSwitchesApply: true,
      recordedProfileChanged: true,
    };
    await render(ActiveProfileActivation);

    await expect
      .element(page.getByText(/Rhys has changed since this switch was recorded/))
      .toBeVisible();
    await page.getByRole("button", { name: "Switch again" }).click();
    await expect.poll(() => renew_args).toEqual([recorded.id]);
  });

  it("says the default profile applies when no switch is active", async () => {
    status_current = { recordedSwitchesApply: true, recordedProfileChanged: false };
    await render(ActiveProfileActivation);

    await expect
      .element(page.getByText("No switch is active. The default profile applies."))
      .toBeVisible();
    expect(page.getByRole("button", { name: "End switch" }).elements()).toHaveLength(0);
  });

  it("shows a reader with therapy.read the switch and offers no action", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    status_current = {
      active: recorded,
      recorded,
      recordedSwitchesApply: true,
      recordedProfileChanged: true,
    };
    await render(ActiveProfileActivation);

    await expect.element(page.getByText("Recorded by Rhys G")).toBeVisible();
    await expect.element(page.getByText("110%")).toBeVisible();
    await expect
      .element(page.getByText(/Rhys has changed since this switch was recorded/))
      .toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });
});
