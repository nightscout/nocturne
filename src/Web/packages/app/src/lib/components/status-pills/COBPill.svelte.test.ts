import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect } from "vitest";
import { page as pageState } from "$app/state";
import { MissingTherapySetting } from "@nocturne/charts";
import type { COBPillData } from "#lib/types/status-pills.js";
import COBPill from "./COBPill.svelte";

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
  });
  afterEach(() => {
    pageState.data = {};
  });

  it("names every missing setting to a reader who cannot set them, and no instruction", async () => {
    pageState.data = { effectivePermissions: ["treatments.read"] };
    render(COBPill, { data: null, cobMissingSettings: SETTINGS.map(([setting]) => setting) });

    await page.getByRole("button", { name: /COB/ }).click();
    for (const [, label, help] of SETTINGS) {
      await expect.element(page.getByText(label)).toBeVisible();
      expect(page.getByText(help).elements()).toHaveLength(0);
    }
  });

  it("shows no number and names every missing setting and where to set it", async () => {
    const { container } = render(COBPill, {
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

  it("gives no reason when there is simply no data", async () => {
    render(COBPill, { data: null });

    await expect.element(page.getByText("---g")).toBeVisible();
    expect(page.getByRole("button", { name: /COB/ }).elements()).toHaveLength(0);
  });

  it("shows the COB it has, not a reason", async () => {
    render(COBPill, {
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
    const view = render(COBPill, { data: { ...withCarbs(), lastCarbs: null } });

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
