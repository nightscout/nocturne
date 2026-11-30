import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { ClockPartAccessDto, ClockSettings } from "@nocturne/api-client";
import DisplaySettings from "./DisplaySettings.svelte";

const settings: ClockSettings = { showAlerts: true, glucoseUnits: "mg/dl", timeFormat: "12" };

function parts(missing?: string): ClockPartAccessDto[] {
  return [
    { type: "settings", feature: "allowAcknowledge", missingScope: missing },
    { type: "settings", feature: "allowSnooze", missingScope: missing },
  ];
}

function show(props: { settings?: ClockSettings; parts?: ClockPartAccessDto[] }) {
  const onSettingsChange = vi.fn();
  render(DisplaySettings, {
    settings: props.settings ?? settings,
    hasBackgroundImage: false,
    open: true,
    onOpenChange: () => {},
    onSettingsChange,
    onReset: () => {},
    parts: props.parts,
  });
  return onSettingsChange;
}

describe("DisplaySettings: acknowledge and snooze from the clock", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["alerts.read"] };
  });

  it("disables both and says why when the owner may not give alerts.readwrite", async () => {
    show({ parts: parts("alerts.readwrite") });

    await expect.element(page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" })).toBeDisabled();
    await expect.element(page.getByRole("checkbox", { name: "Let viewers snooze alerts" })).toBeDisabled();
    await expect.element(page.getByTestId("clock-allowAcknowledge-missing")).toBeVisible();
    await expect.element(page.getByTestId("clock-allowSnooze-missing")).toBeVisible();
  });

  it("disables both until the API says what the owner may give", async () => {
    show({ parts: undefined });

    await expect.element(page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" })).toBeDisabled();
    await expect.element(page.getByRole("checkbox", { name: "Let viewers snooze alerts" })).toBeDisabled();
  });

  it("lets an owner who may give alerts.readwrite turn each on", async () => {
    const onSettingsChange = show({ parts: parts() });

    await page.getByRole("checkbox", { name: "Let viewers snooze alerts" }).click();

    expect(onSettingsChange).toHaveBeenCalledWith(expect.objectContaining({ allowSnooze: true }));
    expect(page.getByTestId("clock-allowSnooze-missing").elements()).toHaveLength(0);
  });

  it("lets an owner who lost the scope still turn an action off", async () => {
    const onSettingsChange = show({
      settings: { ...settings, allowAcknowledge: true },
      parts: parts("alerts.readwrite"),
    });

    const acknowledge = page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" });
    await expect.element(acknowledge).toBeEnabled();
    await acknowledge.click();

    expect(onSettingsChange).toHaveBeenCalledWith(expect.objectContaining({ allowAcknowledge: false }));
  });

  it("turns both off with the alerts they act on", async () => {
    const onSettingsChange = show({
      settings: { ...settings, allowAcknowledge: true, allowSnooze: true },
      parts: parts(),
    });

    await page.getByRole("checkbox", { name: "Show firing alerts" }).click();

    expect(onSettingsChange).toHaveBeenCalledWith(
      expect.objectContaining({ showAlerts: false, allowAcknowledge: false, allowSnooze: false })
    );
  });
});
