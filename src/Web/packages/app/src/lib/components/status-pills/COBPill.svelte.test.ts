import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import { MissingTherapySetting } from "@nocturne/charts";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { COBPillData } from "#lib/types/status-pills.js";
import COBPill from "./COBPill.svelte";

const SET_HERE = { name: "Default", source: "Entered" };
const profile = vi.hoisted(() => ({ inUse: undefined as object | undefined }));

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  getActivationStatus: () => remoteQuery(() => ({ profileInUse: profile.inUse })),
}));

const withCarbs = (): COBPillData => ({ display: "12g" });

const SETTINGS = [
  [
    MissingTherapySetting.InsulinActionTime,
    "No insulin action time",
    "Set a rapid-acting insulin and its action time in Devices.",
  ],
  [MissingTherapySetting.CarbRatio, "No carb ratio", "Set a carb ratio in the therapy profile."],
  [
    MissingTherapySetting.AbsorptionRate,
    "No carbs absorbed per hour",
    "Set the carbs absorbed per hour in the patient record.",
  ],
] as const;

describe("COBPill with an unknown COB", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["*"] };
    profile.inUse = SET_HERE;
  });
  afterEach(() => {
    pageState.data = {};
  });

  it("names every missing setting to a reader who cannot set them, and no instruction", async () => {
    pageState.data = { effectivePermissions: ["treatments.read"] };
    await render(COBPill, { data: null, cobMissingSettings: SETTINGS.map(([setting]) => setting) });

    await page.getByRole("button", { name: /COB/ }).click();
    for (const [, label, help] of SETTINGS) {
      await expect.element(page.getByText(label)).toBeVisible();
      expect(page.getByText(help).elements()).toHaveLength(0);
    }
  });

  it("shows no number and names every missing setting and where to set it", async () => {
    const { container } = await render(COBPill, {
      data: null,
      cobMissingSettings: SETTINGS.map(([setting]) => setting),
    });

    await expect.element(page.getByText("--", { exact: true })).toBeVisible();
    expect(container.textContent).not.toMatch(/\d/);
    await page.getByRole("button", { name: /COB/ }).click();
    for (const [, label, help] of SETTINGS) {
      await expect.element(page.getByText(label)).toBeVisible();
      await expect.element(page.getByText(help)).toBeVisible();
    }
  });

  it("says that the app that manages the profile did not send the carb ratio", async () => {
    profile.inUse = { name: "Default", source: "Synced", sourceName: "MyLife" };
    await render(COBPill, { data: null, cobMissingSettings: [MissingTherapySetting.CarbRatio] });

    await page.getByRole("button", { name: /COB/ }).click();
    await expect
      .element(
        page.getByText(
          "MyLife manages this profile and did not send a carb ratio. Set the value in MyLife, or copy the profile to set it in Nocturne."
        )
      )
      .toBeVisible();
    expect(page.getByText(/^Set a carb ratio/).elements()).toHaveLength(0);
  });

  it("only links to the profile while it is not known who manages it", async () => {
    profile.inUse = undefined;
    await render(COBPill, { data: null, cobMissingSettings: [MissingTherapySetting.CarbRatio] });

    await page.getByRole("button", { name: /COB/ }).click();
    await expect
      .element(page.getByRole("link", { name: "View the therapy profile." }))
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile$/));
    expect(page.getByText(/^Set a carb ratio/).elements()).toHaveLength(0);
  });

  it("gives no reason when there is simply no data", async () => {
    await render(COBPill, { data: null });

    await expect.element(page.getByText("---g")).toBeVisible();
    expect(page.getByRole("button", { name: /COB/ }).elements()).toHaveLength(0);
  });

  it("shows the COB it has, not a reason", async () => {
    await render(COBPill, {
      data: withCarbs(),
      cobMissingSettings: [MissingTherapySetting.CarbRatio],
    });

    await expect.element(page.getByText("12g")).toBeVisible();
    expect(page.getByText("No carb ratio").elements()).toHaveLength(0);
  });
});

describe("COBPill while the carbs have a gap", () => {
  const NOTICE = "Could not load all data.";

  it("says so in place of the last carbs, until a read covers the gap", async () => {
    const view = await render(COBPill, { data: { ...withCarbs(), lastCarbs: null } });

    await page.getByRole("button").click();
    await expect.element(page.getByText("Last carbs")).toBeVisible();
    await expect.element(page.getByText(NOTICE)).toBeVisible();

    await view.rerender({
      data: { ...withCarbs(), lastCarbs: { mills: Date.now(), carbs: 35 } },
    });

    await expect.element(page.getByText(/35g/)).toBeVisible();
    expect(page.getByText(NOTICE).elements()).toHaveLength(0);
  });
});

it("says that the last carbs is loading until the first read lands with none", async () => {
  const view = await render(COBPill, { data: { ...withCarbs(), lastCarbs: "pending" } });

  await page.getByRole("button").click();
  await expect.element(page.getByText("Last carbs")).toBeVisible();
  await expect.element(page.getByText("Loading…")).toBeVisible();

  await view.rerender({ data: { ...withCarbs(), lastCarbs: undefined, source: "Loop" } });

  await expect.element(page.getByText("Loop")).toBeVisible();
  expect(page.getByText("Last carbs").elements()).toHaveLength(0);
});
