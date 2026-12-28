import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import type { ClockPartAccessDto, ClockSettings } from "@nocturne/api-client";
import DisplaySettings from "./DisplaySettings.svelte";

const settings: ClockSettings = { showAlerts: true, glucoseUnits: "mg/dl", timeFormat: "12" };

/**
 * What the API says the caller may turn on: `read` for showing and marking seen, `write` for
 * acting.
 */
function parts(write?: string, read?: string): ClockPartAccessDto[] {
  return [
    { type: "settings", feature: "showAlerts", missingScope: read },
    { type: "settings", feature: "allowMarkSeen", missingScope: read },
    { type: "settings", feature: "allowAcknowledge", missingScope: write },
    { type: "settings", feature: "allowSnooze", missingScope: write },
  ];
}

const cannotReadAlerts = () => parts("alerts.readwrite", "alerts.read");
const alertSettings = [
  "Show active alerts",
  "Let viewers mark alerts as seen",
  "Let viewers acknowledge alerts",
  "Let viewers snooze alerts",
];

async function show(props: {
  settings?: ClockSettings;
  parts?: ClockPartAccessDto[];
  savedSettings?: ClockSettings;
}) {
  const onSettingsChange = vi.fn();
  await render(DisplaySettings, {
    settings: props.settings ?? settings,
    open: true,
    onOpenChange: () => {},
    onSettingsChange,
    onReset: () => {},
    parts: props.parts,
    savedSettings: props.savedSettings,
  });
  return onSettingsChange;
}

describe("DisplaySettings: acknowledge and snooze from the clock", () => {
  it("disables both and says why when the owner may not give alerts.readwrite", async () => {
    await show({ parts: parts("alerts.readwrite") });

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
    await show({ parts: undefined });

    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" }))
      .toBeDisabled();
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers snooze alerts" }))
      .toBeDisabled();
  });

  it("lets an owner who may give alerts.readwrite turn each on", async () => {
    const onSettingsChange = await show({ parts: parts() });

    await page.getByRole("checkbox", { name: "Let viewers snooze alerts" }).click();

    expect(onSettingsChange).toHaveBeenCalledWith(expect.objectContaining({ allowSnooze: true }));
    expect(page.getByTestId("clock-allowSnooze-missing").elements()).toHaveLength(0);
  });

  it("says a snooze from the clock can be made longer while glucose goes back to range", async () => {
    await show({ parts: parts() });

    await expect
      .element(
        page.getByText("Nocturne can make the snooze longer while glucose goes back to range.", {
          exact: false,
        })
      )
      .toBeVisible();
  });

  it("says a kept action is not offered now, and why, and lets the owner turn it off", async () => {
    const onSettingsChange = await show({
      settings: { ...settings, allowAcknowledge: true },
      parts: parts("alerts.readwrite"),
    });

    await expect
      .element(page.getByTestId("clock-allowAcknowledge-not-offered"))
      .toMatchTextContent("The clock does not offer this now.");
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
    const onSettingsChange = await show({
      settings: { ...settings, allowAcknowledge: true, allowSnooze: true },
      parts: parts(),
    });

    await page.getByRole("checkbox", { name: "Show active alerts" }).click();

    expect(onSettingsChange).toHaveBeenCalledWith(
      expect.objectContaining({ showAlerts: false, allowAcknowledge: false, allowSnooze: false })
    );
  });
});

describe("DisplaySettings: a member who may not give alerts.read", () => {
  it("shows every alert setting, turned off and disabled, with the reason", async () => {
    await show({
      settings: { ...settings, showAlerts: false },
      parts: cannotReadAlerts(),
    });

    for (const name of alertSettings) {
      await expect.element(page.getByRole("checkbox", { name })).toBeDisabled();
    }
    await expect
      .element(page.getByTestId("clock-showAlerts-missing"))
      .toMatchTextContent(/You need the ".+" permission\./);
    await expect.element(page.getByTestId("clock-allowMarkSeen-missing")).toBeVisible();
    expect(page.getByTestId("clock-showAlerts-not-offered").elements()).toHaveLength(0);
  });

  it("says alerts left on are not offered now, and lets the member turn them off", async () => {
    const onSettingsChange = await show({
      settings: {
        ...settings,
        showAlerts: true,
        allowMarkSeen: true,
        allowSnooze: true,
      },
      parts: cannotReadAlerts(),
    });

    await expect
      .element(page.getByTestId("clock-showAlerts-not-offered"))
      .toMatchTextContent("The clock does not offer this now.");
    await expect.element(page.getByTestId("clock-allowMarkSeen-not-offered")).toBeVisible();
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers acknowledge alerts" }))
      .toBeDisabled();

    const markSeen = page.getByRole("checkbox", {
      name: "Let viewers mark alerts as seen",
    });
    await expect.element(markSeen).toBeEnabled();
    await markSeen.click();
    expect(onSettingsChange).toHaveBeenLastCalledWith(
      expect.objectContaining({ allowMarkSeen: false, showAlerts: true })
    );

    const showAlerts = page.getByRole("checkbox", {
      name: "Show active alerts",
    });
    await expect.element(showAlerts).toBeEnabled();
    await showAlerts.click();
    expect(onSettingsChange).toHaveBeenLastCalledWith(
      expect.objectContaining({
        showAlerts: false,
        allowMarkSeen: false,
        allowAcknowledge: false,
        allowSnooze: false,
      })
    );
  });

  it("lets the member turn back on a setting the saved face has on, before saving", async () => {
    const saved = { ...settings, showAlerts: true, allowMarkSeen: true };
    const onSettingsChange = await show({
      settings: { ...saved, allowMarkSeen: false },
      savedSettings: saved,
      parts: cannotReadAlerts(),
    });

    const markSeen = page.getByRole("checkbox", {
      name: "Let viewers mark alerts as seen",
    });
    await expect.element(markSeen).toBeEnabled();
    await markSeen.click();
    expect(onSettingsChange).toHaveBeenLastCalledWith(
      expect.objectContaining({ allowMarkSeen: true })
    );
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers snooze alerts" }))
      .toBeDisabled();
  });

  it("lets a member who may give alerts.read turn alerts on", async () => {
    const onSettingsChange = await show({
      settings: { ...settings, showAlerts: false },
      parts: parts(),
    });

    await page.getByRole("checkbox", { name: "Show active alerts" }).click();

    expect(onSettingsChange).toHaveBeenCalledWith(expect.objectContaining({ showAlerts: true }));
    expect(page.getByTestId("clock-showAlerts-missing").elements()).toHaveLength(0);
  });
});

describe("DisplaySettings: the limits of a clock beside each alert setting", () => {
  it("says a clock that only shows alerts cannot stop one, and needs a press for sound", async () => {
    await show({ parts: parts() });

    const limits = page.getByTestId("clock-showAlerts-limits");
    await expect.element(limits).toMatchTextContent(/It cannot stop an alert\./);
    await expect.element(limits).toMatchTextContent(/Sound on this screen/);
  });

  it("drops the claim that the clock cannot stop an alert once it can acknowledge one", async () => {
    await show({ settings: { ...settings, allowAcknowledge: true }, parts: parts() });

    await expect
      .element(page.getByTestId("clock-showAlerts-limits"))
      .not.toMatchTextContent(/It cannot stop an alert\./);
  });

  it("says marking an alert seen does not stop it", async () => {
    await show({ parts: parts() });

    await expect
      .element(page.getByTestId("clock-allowMarkSeen-limits"))
      .toMatchTextContent(/It does not stop the alert\./);
    await expect
      .element(page.getByRole("checkbox", { name: "Let viewers mark alerts as seen" }))
      .toBeEnabled();
  });
});

describe("DisplaySettings: the snooze a press makes", () => {
  it("names the snooze length the API reports", async () => {
    await show({
      parts: [
        { type: "settings", feature: "allowAcknowledge" },
        { type: "settings", feature: "allowSnooze", snoozeMinutes: 12 },
      ],
    });

    await expect.element(page.getByText(/snooze an alert for 12 minutes\./)).toBeVisible();
  });

  it("names no length until the API answers", async () => {
    await show({ parts: undefined });

    await expect
      .element(page.getByText(/hold a button to snooze an alert\. This stops/))
      .toBeVisible();
  });
});

describe("DisplaySettings: the controls and their limits", () => {
  it("names each control by its label", async () => {
    await show({
      settings: {
        ...settings,
        staleMinutes: 13,
        backgroundImage: "https://images.example/a.png",
      },
    });

    await expect.element(page.getByRole("button", { name: "Display settings" })).toBeVisible();
    for (const name of ["Glucose units", "Time format"]) {
      await expect.element(page.getByLabelText(name, { exact: true })).toBeVisible();
    }
    for (const name of [
      "Color the background by glucose",
      "Always show time",
      "Screensaver: the clock moves around the screen",
    ]) {
      await expect.element(page.getByRole("checkbox", { name })).toBeVisible();
    }
    await expect
      .element(page.getByRole("textbox", { name: "Background image address" }))
      .toBeVisible();
    await expect.element(page.getByRole("slider", { name: "Image opacity" })).toBeVisible();
    await expect
      .element(page.getByRole("slider", { name: "Minutes before a reading is marked as old" }))
      .toBeVisible();
  });

  it("says the check for old readings is off at 0, and for how long a reading is new otherwise", async () => {
    await show({ settings: { ...settings, staleMinutes: 0 } });

    await expect.element(page.getByText("Old readings are not marked")).toBeVisible();
    await expect.element(page.getByText(/^The check is off\./)).toBeVisible();
    await expect
      .element(page.getByRole("slider", { name: /marked as old/ }))
      .toHaveAttribute("aria-valuetext", "Off");
  });

  it("shows the limit the clock has, without the warning", async () => {
    await show({ settings: { ...settings, staleMinutes: 13 } });

    await expect.element(page.getByText("Mark a reading as old after 13 minutes")).toBeVisible();
    expect(page.getByText(/^The check is off\./).query()).toBeNull();
  });

  it("refuses an image address that is not https, and always says what the host sees", async () => {
    await show({ settings: { ...settings, backgroundImage: "http://images.example/a.png" } });

    const address = page.getByRole("textbox", { name: "Background image address" });
    await expect.element(address).toHaveAttribute("aria-invalid", "true");
    await expect
      .element(address)
      .toHaveAccessibleDescription(/IP address.*Enter an image address that starts with https/);
    expect(page.getByRole("slider", { name: "Image opacity" }).query()).toBeNull();
  });
});
