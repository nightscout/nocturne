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

    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" }))
      .toBeDisabled();
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers snooze alerts" }))
      .toBeDisabled();
    await expect.element(page.getByTestId("clock-allowAcknowledge-missing")).toBeVisible();
    await expect.element(page.getByTestId("clock-allowSnooze-missing")).toBeVisible();
  });

  it("disables both until the API says what the owner may give", async () => {
    show({ parts: undefined });

    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" }))
      .toBeDisabled();
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers snooze alerts" }))
      .toBeDisabled();
  });

  it("lets an owner who may give alerts.readwrite turn each on", async () => {
    const onSettingsChange = show({ parts: parts() });

    await page.getByRole("checkbox", { name: "Let viewers snooze alerts" }).click();

    expect(onSettingsChange).toHaveBeenCalledWith(expect.objectContaining({ allowSnooze: true }));
    expect(page.getByTestId("clock-allowSnooze-missing").elements()).toHaveLength(0);
  });

  it("says a snooze from the clock can be made longer while glucose goes back to range", async () => {
    show({ parts: parts() });

    await expect
      .element(
        page.getByText("Nocturne can make the snooze longer while glucose goes back to range.", {
          exact: false,
        })
      )
      .toBeVisible();
  });

  it("says a kept action is not offered now, and why, and lets the owner turn it off", async () => {
    const onSettingsChange = show({
      settings: { ...settings, allowAcknowledge: true },
      parts: parts("alerts.readwrite"),
    });

    await expect
      .element(page.getByTestId("clock-allowAcknowledge-not-offered"))
      .toHaveTextContent("The clock does not offer this now.");
    await expect.element(page.getByTestId("clock-allowAcknowledge-missing")).toBeVisible();
    expect(page.getByTestId("clock-allowSnooze-not-offered").elements()).toHaveLength(0);

    const acknowledge = page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" });
    await expect.element(acknowledge).toBeEnabled();
    await acknowledge.click();

    expect(onSettingsChange).toHaveBeenCalledWith(
      expect.objectContaining({ allowAcknowledge: false })
    );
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

describe("DisplaySettings: the limits of a clock beside each alert setting", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["alerts.read"] };
  });

  it("says a clock that only shows alerts cannot stop one, and needs a press for sound", async () => {
    show({ parts: parts() });

    const limits = page.getByTestId("clock-showAlerts-limits");
    await expect.element(limits).toHaveTextContent(/It cannot stop an alert\./);
    await expect.element(limits).toHaveTextContent(/Sound on this screen/);
  });

  it("drops the claim that the clock cannot stop an alert once it can acknowledge one", async () => {
    show({ settings: { ...settings, allowAcknowledge: true }, parts: parts() });

    await expect
      .element(page.getByTestId("clock-showAlerts-limits"))
      .not.toHaveTextContent(/It cannot stop an alert\./);
  });

  it("says marking an alert seen does not stop it", async () => {
    show({ parts: parts() });

    await expect
      .element(page.getByTestId("clock-allowMarkSeen-limits"))
      .toHaveTextContent(/It does not stop the alert\./);
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers mark alerts as seen" }))
      .toBeEnabled();
  });
});

describe("DisplaySettings: the snooze a press makes", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["alerts.read"] };
  });

  it("names the snooze length the API reports", async () => {
    show({
      parts: [
        { type: "settings", feature: "allowAcknowledge" },
        { type: "settings", feature: "allowSnooze", snoozeMinutes: 12 },
      ],
    });

    await expect.element(page.getByText(/snooze an alert for 12 minutes\./)).toBeVisible();
  });

  it("names no length until the API answers", async () => {
    show({ parts: undefined });

    await expect
      .element(page.getByText(/hold a button to snooze an alert\. This stops/))
      .toBeVisible();
  });
});
