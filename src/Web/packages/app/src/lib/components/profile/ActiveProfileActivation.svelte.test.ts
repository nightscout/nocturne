import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";

let status_current: unknown;
let renew_args: unknown[];
let end_args: unknown[];

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  getActivationStatus: () =>
    remoteQuery(() => status_current, { refresh: () => Promise.resolve() }),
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
    expect(page.getByRole("button", { name: "Switch again" }).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "End switch" }).click();
    await expect.poll(() => end_args).toEqual([recorded.id]);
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
