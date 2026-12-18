import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const profiles = vi.hoisted(() => ({ create: vi.fn() }));
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  createCarbRatioSchedule: profiles.create,
}));

import CarbRatioCard from "./CarbRatioCard.svelte";

const schedule = {
  profileName: "Default",
  entries: [
    { time: "00:00", value: 10 },
    { time: "06:00", value: 8 },
  ],
};

beforeEach(() => {
  profiles.create.mockReset().mockResolvedValue({});
});

describe("CarbRatioCard", () => {
  it("edits an existing time block and saves a new timestamped schedule", async () => {
    render(CarbRatioCard, { profileName: "Default", schedule });
    await page.getByRole("button", { name: "Edit" }).click();

    const value = page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 06:00" });
    await userEvent.fill(value, "8.5");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => profiles.create.mock.calls.length).toBe(1);
    const [call] = profiles.create.mock.calls[0];
    expect(call).toMatchObject({
      profileName: "Default",
      dataSource: "manual",
      entries: [
        { time: "00:00", timeAsSeconds: 0, value: 10 },
        { time: "06:00", timeAsSeconds: 21600, value: 8.5 },
      ],
    });
    expect(new Date(call.timestamp).toISOString()).toBe(call.timestamp);
  });

  it("starts a new carb ratio schedule blank and saves once a ratio is filled", async () => {
    render(CarbRatioCard, { profileName: "Default", schedule: null });
    await page.getByRole("button", { name: "Set carb ratios" }).click();

    const value = page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 00:00" });
    await expect.element(value).toHaveValue(null);
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();

    await userEvent.fill(value, "12");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => profiles.create.mock.calls.length).toBe(1);
    const [call] = profiles.create.mock.calls[0];
    expect(call).toMatchObject({
      profileName: "Default",
      entries: [{ time: "00:00", timeAsSeconds: 0, value: 12 }],
    });
  });

  it("blocks saving a zero ratio and says why", async () => {
    render(CarbRatioCard, { profileName: "Default", schedule });
    await page.getByRole("button", { name: "Edit" }).click();

    await userEvent.fill(
      page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 00:00" }),
      "0"
    );
    await userEvent.tab();
    await expect.element(page.getByText("Carb ratios must be greater than zero.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  it("blocks saving duplicate start times and says why", async () => {
    render(CarbRatioCard, {
      profileName: "Default",
      schedule: {
        profileName: "Default",
        entries: [{ time: "12:00", value: 10 }],
      },
    });
    await page.getByRole("button", { name: "Edit" }).click();

    await page.getByRole("button", { name: "Add time block" }).click();
    const added = page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 12:00" }).last();
    await userEvent.fill(added, "8");
    await userEvent.tab();

    await expect.element(page.getByText("Time blocks must have unique start times.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  it("keeps the editor open and shows why a save failed", async () => {
    profiles.create.mockRejectedValueOnce({
      status: 400,
      body: { message: "A newer carb ratio schedule exists." },
    });
    render(CarbRatioCard, { profileName: "Default", schedule });

    await page.getByRole("button", { name: "Edit" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.element(page.getByText("A newer carb ratio schedule exists.")).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 00:00" }))
      .toBeVisible();
  });

  it("discards the previous profile's draft when the profile changes", async () => {
    const view = render(CarbRatioCard, { profileName: "Alpha", schedule });
    await page.getByRole("button", { name: "Edit" }).click();
    await userEvent.fill(
      page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 00:00" }),
      "15"
    );
    await userEvent.tab();

    await view.rerender({
      profileName: "Beta",
      schedule: {
        profileName: "Beta",
        entries: [{ time: "00:00", value: 7 }],
      },
    });

    await expect.element(page.getByRole("button", { name: "Edit" })).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Carb ratios (I:C) from 00:00" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByText("7", { exact: true })).toBeVisible();
  });

  it("hides editing for a read-only profile", async () => {
    render(CarbRatioCard, { profileName: "Default", schedule, readOnly: true });

    await expect.element(page.getByText("Carb ratios (I:C)")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Edit" })).not.toBeInTheDocument();
  });

  it("hides the empty-state action for a read-only profile with no schedule", async () => {
    render(CarbRatioCard, { profileName: "Default", schedule: null, readOnly: true });

    await expect.element(page.getByText("No carb ratios configured")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Set carb ratios" }))
      .not.toBeInTheDocument();
  });
});
