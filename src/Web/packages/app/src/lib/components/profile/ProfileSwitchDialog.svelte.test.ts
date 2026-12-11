import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { error } from "@sveltejs/kit";

let create_impl: () => Promise<unknown>;
let create_args: unknown[];
let status_current: unknown;

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  createActivation: (args: unknown) => {
    create_args.push(args);
    return create_impl();
  },
  getActivationStatus: () => ({ current: status_current, loading: false, error: undefined }),
}));

import ProfileSwitchDialog from "./ProfileSwitchDialog.svelte";
import { words } from "#lib/test-utils/words.js";

// The dialog focuses its first field a frame after it opens. A `fill` of another field that
// lands before that frame has its text typed into the first field instead.
async function open_dialog() {
  render(ProfileSwitchDialog, { props: { open: true, profileName: "Rhys" } });
  await expect.element(page.getByLabelText("Percentage")).toHaveFocus();
}

const record = () => page.getByRole("button", { name: "Record switch" });

describe("ProfileSwitchDialog", () => {
  beforeEach(() => {
    create_impl = () => Promise.resolve({ id: "a" });
    create_args = [];
    status_current = { recordedSwitchesApply: true };
  });

  it("says the switch is not sent to the pump", async () => {
    await open_dialog();

    await expect.element(page.getByText("Switch to Rhys")).toBeVisible();
    await expect
      .element(
        page.getByText(
          words("not sent to your pump, and AAPS and Nightscout followers never see it")
        )
      )
      .toBeVisible();
    expect(
      page.getByText(words("is reporting the profile your pump runs")).elements()
    ).toHaveLength(0);
  });

  it("warns that an AID system's reported profile is followed while it reports", async () => {
    status_current = {
      recordedSwitchesApply: false,
      reported: { app: "AAPS", baseProfileName: "Pump", phase: "Effective" },
    };
    await open_dialog();

    await expect
      .element(page.getByText(words("AAPS is reporting the profile your pump runs")))
      .toBeVisible();
  });

  it("records a permanent switch at 100% with no shift by default", async () => {
    await open_dialog();

    await record().click();

    await expect
      .poll(() => create_args)
      .toEqual([
        {
          baseProfileName: "Rhys",
          percentage: 100,
          timeshiftHours: 0,
          durationMinutes: null,
          notes: null,
        },
      ]);
  });

  it("sends the percentage, shift, a temporary length in minutes and notes", async () => {
    await open_dialog();

    await page.getByLabelText("Percentage").fill("110");
    await page.getByLabelText("Timeshift (hours)").fill("-2");
    await page.getByLabelText("Temporary").click();
    await page.getByLabelText("Duration").fill("3");
    await page.getByRole("radio", { name: "Hours" }).click();
    await page.getByLabelText("Notes").fill("sick day");
    await record().click();

    await expect
      .poll(() => create_args)
      .toEqual([
        {
          baseProfileName: "Rhys",
          percentage: 110,
          timeshiftHours: -2,
          durationMinutes: 180,
          notes: "sick day",
        },
      ]);
  });

  it("states when the 06:00 settings start under the entered shift", async () => {
    await open_dialog();

    await page.getByLabelText("Timeshift (hours)").fill("2");
    await expect
      .element(page.getByText("+2 h: your 06:00 settings start at 08:00"))
      .toBeVisible();

    await page.getByLabelText("Timeshift (hours)").fill("-7");
    await expect
      .element(page.getByText("-7 h: your 06:00 settings start at 23:00"))
      .toBeVisible();

    await page.getByLabelText("Timeshift (hours)").fill("0");
    expect(
      page.getByText(/your 06:00 settings start at/).elements()
    ).toHaveLength(0);
  });

  it("refuses a percentage outside 30 to 250", async () => {
    await open_dialog();

    await page.getByLabelText("Percentage").fill("300");

    await expect.element(page.getByText("Enter a whole number from 30 to 250.")).toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it("refuses a shift beyond 23 hours", async () => {
    await open_dialog();

    await page.getByLabelText("Timeshift (hours)").fill("24");

    await expect.element(page.getByText("Enter a whole number from -23 to 23.")).toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it("refuses a temporary length longer than 7 days", async () => {
    await open_dialog();

    await page.getByLabelText("Temporary").click();
    await page.getByLabelText("Duration").fill("169");
    await page.getByRole("radio", { name: "Hours" }).click();

    await expect.element(page.getByText("Enter a length from 1 minute to 7 days.")).toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it("shows the server's reason when the switch is refused", async () => {
    create_impl = () => Promise.reject(error(400, "Percentage must be between 30 and 250."));
    await open_dialog();

    await record().click();

    await expect.element(page.getByText("Percentage must be between 30 and 250.")).toBeVisible();
  });
});
