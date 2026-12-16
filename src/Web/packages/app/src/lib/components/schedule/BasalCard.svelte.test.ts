import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const profiles = vi.hoisted(() => ({ create: vi.fn() }));
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  createBasalSchedule: profiles.create,
}));

import BasalCard from "./BasalCard.svelte";

const schedule = {
  profileName: "Default",
  entries: [
    { time: "00:00", value: 0.8 },
    { time: "06:00", value: 1.1 },
  ],
};

beforeEach(() => {
  profiles.create.mockReset().mockResolvedValue({});
});

describe("BasalCard", () => {
  it("edits an existing time block and saves a new timestamped schedule", async () => {
    render(BasalCard, { profileName: "Default", schedule });
    await page.getByRole("button", { name: "Edit" }).click();

    const value = page.getByRole("spinbutton", { name: "Basal rates from 06:00" });
    await userEvent.fill(value, "0.95");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => profiles.create.mock.calls.length).toBe(1);
    const [call] = profiles.create.mock.calls[0];
    expect(call).toMatchObject({
      profileName: "Default",
      dataSource: "manual",
      entries: [
        { time: "00:00", timeAsSeconds: 0, value: 0.8 },
        { time: "06:00", timeAsSeconds: 21600, value: 0.95 },
      ],
    });
    expect(new Date(call.timestamp).toISOString()).toBe(call.timestamp);
  });

  it("starts a new basal schedule blank and saves once a rate is filled", async () => {
    render(BasalCard, { profileName: "Default", schedule: null });
    await page.getByRole("button", { name: "Set basal rates" }).click();

    const value = page.getByRole("spinbutton", { name: "Basal rates from 00:00" });
    await expect.element(value).toHaveValue(null);
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();

    await userEvent.fill(value, "0.75");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => profiles.create.mock.calls.length).toBe(1);
    const [call] = profiles.create.mock.calls[0];
    expect(call).toMatchObject({
      profileName: "Default",
      entries: [{ time: "00:00", timeAsSeconds: 0, value: 0.75 }],
    });
  });

  it("blocks saving a zero rate and says why", async () => {
    render(BasalCard, { profileName: "Default", schedule });
    await page.getByRole("button", { name: "Edit" }).click();

    await userEvent.fill(page.getByRole("spinbutton", { name: "Basal rates from 00:00" }), "0");
    await userEvent.tab();
    await expect.element(page.getByText("Basal rates must be greater than zero.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  it("blocks saving duplicate start times and says why", async () => {
    render(BasalCard, {
      profileName: "Default",
      schedule: {
        profileName: "Default",
        entries: [{ time: "12:00", value: 1 }],
      },
    });
    await page.getByRole("button", { name: "Edit" }).click();

    await page.getByRole("button", { name: "Add time block" }).click();
    const added = page.getByRole("spinbutton", { name: "Basal rates from 12:00" }).last();
    await userEvent.fill(added, "0.5");
    await userEvent.tab();

    await expect.element(page.getByText("Time blocks must have unique start times.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  it("keeps the editor open and shows why a save failed", async () => {
    profiles.create.mockRejectedValueOnce({
      status: 400,
      body: { message: "A newer basal schedule exists." },
    });
    render(BasalCard, { profileName: "Default", schedule });

    await page.getByRole("button", { name: "Edit" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.element(page.getByText("A newer basal schedule exists.")).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Basal rates from 00:00" }))
      .toBeVisible();
  });

  it("discards the previous profile's draft when the profile changes", async () => {
    const view = render(BasalCard, { profileName: "Alpha", schedule });
    await page.getByRole("button", { name: "Edit" }).click();
    await userEvent.fill(page.getByRole("spinbutton", { name: "Basal rates from 00:00" }), "0.95");
    await userEvent.tab();

    await view.rerender({
      profileName: "Beta",
      schedule: {
        profileName: "Beta",
        entries: [{ time: "00:00", value: 0.7 }],
      },
    });

    await expect.element(page.getByRole("button", { name: "Edit" })).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Basal rates from 00:00" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByText("0.7", { exact: true })).toBeVisible();
  });

  it("hides editing for a read-only profile", async () => {
    render(BasalCard, { profileName: "Default", schedule, readOnly: true });

    await expect.element(page.getByText("Basal rates")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Edit" })).not.toBeInTheDocument();
  });

  it("hides the empty-state action for a read-only profile with no schedule", async () => {
    render(BasalCard, { profileName: "Default", schedule: null, readOnly: true });

    await expect.element(page.getByText("No basal rates configured")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Set basal rates" }))
      .not.toBeInTheDocument();
  });
});
