import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { error } from "@sveltejs/kit";
import { CreateProfileActivationRequestSchema } from "@nocturne/api-client/schemas";

let create_impl: () => Promise<unknown>;
let create_args: unknown[];
let status_current: unknown;

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  createActivation: (args: unknown) => {
    create_args.push(args);
    return create_impl();
  },
  getActivationStatus: () => remoteQuery(() => status_current),
}));

import ProfileSwitchDialog from "./ProfileSwitchDialog.svelte";
import { overlayFocused, renderDialog } from "#lib/test-utils/overlay-focus.js";
import { words } from "#lib/test-utils/words.js";

async function open_dialog() {
  return renderDialog(ProfileSwitchDialog, {
    props: { open: true, profileName: "Rhys@@@@@1700000000000", displayName: "Rhys" },
  });
}

const percentageRule = CreateProfileActivationRequestSchema.shape.percentage.unwrap();
const percentage = {
  minValue: percentageRule.minValue ?? 0,
  maxValue: percentageRule.maxValue ?? 0,
};
const timeshiftRule = CreateProfileActivationRequestSchema.shape.timeshiftHours.unwrap();
const timeshift = {
  minValue: timeshiftRule.minValue ?? 0,
  maxValue: timeshiftRule.maxValue ?? 0,
};

const durationRule = CreateProfileActivationRequestSchema.shape.durationMinutes
  .unwrap()
  .def.in.unwrap()
  .unwrap();
const maxDurationHours = (durationRule.maxValue ?? 0) / 60;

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

    await expect
      .element(page.getByRole("heading", { name: "Switch to Rhys", exact: true }))
      .toBeVisible();
    await record().click();

    await expect
      .poll(() => create_args)
      .toEqual([
        {
          baseProfileName: "Rhys@@@@@1700000000000",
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
          baseProfileName: "Rhys@@@@@1700000000000",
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
    await expect.element(page.getByText("+2 h: your 06:00 settings start at 08:00")).toBeVisible();

    await page.getByLabelText("Timeshift (hours)").fill("-7");
    await expect.element(page.getByText("-7 h: your 06:00 settings start at 23:00")).toBeVisible();

    await page.getByLabelText("Timeshift (hours)").fill("0");
    expect(page.getByText(/your 06:00 settings start at/).elements()).toHaveLength(0);
  });

  it("sends the length in the unit chosen last", async () => {
    await open_dialog();

    await page.getByLabelText("Temporary").click();
    await page.getByLabelText("Duration").fill("90");
    await page.getByRole("radio", { name: "Hours" }).click();
    await page.getByRole("radio", { name: "Minutes" }).click();
    await record().click();

    await expect.poll(() => create_args).toMatchObject([{ durationMinutes: 90 }]);
  });

  it("refuses a temporary length of 0", async () => {
    await open_dialog();

    await page.getByLabelText("Temporary").click();
    await page.getByLabelText("Duration").fill("0");

    await expect.element(page.getByText(/^Enter a length from 1 minute to/)).toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it.each(["Cancel", "Record switch"])(
    "opens at 100%, with no shift and not temporary, after %s closed an earlier switch",
    async (closing) => {
      const view = await open_dialog();
      await page.getByLabelText("Percentage").fill("150");
      await page.getByLabelText("Timeshift (hours)").fill("2");
      await page.getByLabelText("Temporary").click();
      await page.getByRole("button", { name: closing }).click();
      await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();

      await view.rerender({ open: false });
      await view.rerender({ open: true });
      await overlayFocused();

      await expect.element(page.getByLabelText("Percentage")).toHaveValue(100);
      await expect.element(page.getByLabelText("Timeshift (hours)")).toHaveValue(0);
      await expect.element(page.getByLabelText("Temporary")).not.toBeChecked();
    }
  );

  it("offers the range the schema allows", async () => {
    await open_dialog();

    const percentageField = page.getByLabelText("Percentage");
    const timeshiftField = page.getByLabelText("Timeshift (hours)");
    await expect.element(percentageField).toHaveAttribute("min", String(percentage.minValue));
    await expect.element(percentageField).toHaveAttribute("max", String(percentage.maxValue));
    await expect.element(timeshiftField).toHaveAttribute("min", String(timeshift.minValue));
    await expect.element(timeshiftField).toHaveAttribute("max", String(timeshift.maxValue));
  });

  it("refuses a percentage above the schema's largest", async () => {
    await open_dialog();

    await page.getByLabelText("Percentage").fill(String(percentage.maxValue + 1));

    await expect
      .element(
        page.getByText(
          `Enter a whole number from ${percentage.minValue} to ${percentage.maxValue}.`
        )
      )
      .toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it("accepts a percentage at the schema's smallest", async () => {
    await open_dialog();

    await page.getByLabelText("Percentage").fill(String(percentage.minValue));

    await expect.element(record()).toBeEnabled();
  });

  it("refuses a shift beyond the schema's largest", async () => {
    await open_dialog();

    await page.getByLabelText("Timeshift (hours)").fill(String(timeshift.maxValue + 1));

    await expect
      .element(
        page.getByText(`Enter a whole number from ${timeshift.minValue} to ${timeshift.maxValue}.`)
      )
      .toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it("refuses a temporary length longer than the schema allows", async () => {
    await open_dialog();

    await page.getByLabelText("Temporary").click();
    await page.getByLabelText("Duration").fill(String(maxDurationHours + 1));
    await page.getByRole("radio", { name: "Hours" }).click();

    await expect
      .element(page.getByText(`Enter a length from 1 minute to ${maxDurationHours / 24} days.`))
      .toBeVisible();
    await expect.element(record()).toBeDisabled();
  });

  it("shows the server's reason when the switch is refused", async () => {
    create_impl = () => Promise.reject(error(400, "Percentage must be between 30 and 250."));
    await open_dialog();

    await record().click();

    await expect.element(page.getByText("Percentage must be between 30 and 250.")).toBeVisible();
  });
});
