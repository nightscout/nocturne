import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import type { ClockPartAccessDto, ClockSettings } from "@nocturne/api-client";
import ClockScreenSetupDialog from "./ClockScreenSetupDialog.svelte";
import { words } from "#lib/test-utils/words.js";

const faceId = "11111111-1111-1111-1111-111111111111";

function parts(missing?: string): ClockPartAccessDto[] {
  return [
    { type: "settings", feature: "allowAcknowledge", missingScope: missing },
    { type: "settings", feature: "allowSnooze", missingScope: missing, snoozeMinutes: 12 },
  ];
}

async function show(
  settings: ClockSettings | undefined,
  missing?: string,
  extra: {
    parts?: ClockPartAccessDto[] | null;
    partsFailed?: boolean;
    settingsFailed?: boolean;
  } = {}
) {
  await render(ClockScreenSetupDialog, {
    open: true,
    onOpenChange: () => {},
    faceId,
    faceName: "Kitchen",
    settings,
    parts: extra.parts === null ? undefined : (extra.parts ?? parts(missing)),
    partsFailed: extra.partsFailed,
    settingsFailed: extra.settingsFailed,
  });
}

const alertsSection = () => page.getByTestId("clock-screen-setup-alerts");

describe("ClockScreenSetupDialog", () => {
  it("gives the link as a QR code and as text, and says the device does not sign in", async () => {
    await show({ showAlerts: false });

    await expect
      .element(page.getByText("Open this on the device. It does not need to sign in."))
      .toBeVisible();
    await expect
      .element(page.getByRole("img", { name: "QR code of the clock link" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("textbox", { name: "Clock link" }))
      .toHaveValue(`http://localhost/clock/${faceId}`);
    await expect.element(page.getByRole("button", { name: "Copy link" })).toBeVisible();
  });

  it("says who can see the clock and how to stop it", async () => {
    await show({ showAlerts: false });

    await expect
      .element(
        page.getByText("Anyone with this link can see the clock. They do not need an account.")
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          words("To stop all screens, delete this clock face. The link then stops working")
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText(words("each open screen shows that the clock cannot be found")))
      .toBeVisible();
  });

  it("says a face without alerts shows none, and has nothing on alerts to say", async () => {
    await show({ showAlerts: false });

    await expect.element(page.getByText(/It does not show alerts\./)).toBeVisible();
    expect(alertsSection().query()).toBeNull();
  });

  it("says a face that only shows alerts cannot stop them", async () => {
    await show({ showAlerts: true });

    await expect.element(alertsSection()).toBeVisible();
    await expect
      .element(alertsSection().getByText("A person at the screen cannot stop the alert."))
      .toBeVisible();
    expect(
      alertsSection()
        .getByText(/acknowledge the alert/)
        .query()
    ).toBeNull();
    expect(
      alertsSection()
        .getByText(/snooze the alert/)
        .query()
    ).toBeNull();
    await expect.element(alertsSection().getByText(/Sound on this screen/)).toBeVisible();
  });

  it("says what acknowledge and snooze do when the face allows them", async () => {
    await show({
      showAlerts: true,
      allowAcknowledge: true,
      allowSnooze: true,
      allowMarkSeen: true,
    });

    await expect
      .element(
        alertsSection().getByText(words("stops the alert for all people, also on their phones."))
      )
      .toBeVisible();
    await expect
      .element(alertsSection().getByText(words("snooze the alert for 12 minutes for each press")))
      .toBeVisible();
    await expect
      .element(
        alertsSection().getByText(
          words("Nocturne can make the snooze longer while glucose goes back to range")
        )
      )
      .toBeVisible();
    await expect
      .element(alertsSection().getByText(words("It does not stop the alert.")))
      .toBeVisible();
    expect(
      alertsSection().getByText("A person at the screen cannot stop the alert.").query()
    ).toBeNull();
  });

  it("gives no length for a snooze when the API does not name one", async () => {
    await show({ showAlerts: true, allowSnooze: true }, undefined, {
      parts: [{ type: "settings", feature: "allowSnooze" }],
    });

    await expect
      .element(alertsSection().getByText(/A person can hold a button to snooze the alert\./))
      .toBeVisible();
    expect(
      alertsSection()
        .getByText(/minutes/)
        .query()
    ).toBeNull();
  });

  it("says the clock does not offer an action the owner may no longer give", async () => {
    await show({ showAlerts: true, allowAcknowledge: true }, "alerts.readwrite");

    await expect
      .element(alertsSection().getByText(/The clock does not offer acknowledge now\./))
      .toBeVisible();
    await expect
      .element(alertsSection().getByText("A person at the screen cannot stop the alert."))
      .toBeVisible();
  });

  it("says nothing of what the screen can do until it knows what the owner may give", async () => {
    await show({ showAlerts: true, allowAcknowledge: true, allowSnooze: true }, undefined, {
      parts: null,
    });

    await expect.element(alertsSection()).toBeVisible();
    expect(
      alertsSection()
        .getByText(/acknowledge the alert/)
        .query()
    ).toBeNull();
    expect(
      alertsSection()
        .getByText(/cannot stop the alert/)
        .query()
    ).toBeNull();
  });

  it("says it could not read what the owner may give", async () => {
    await show({ showAlerts: true, allowAcknowledge: true }, undefined, {
      parts: null,
      partsFailed: true,
    });

    await expect.element(page.getByTestId("clock-screen-setup-parts-failed")).toBeVisible();
    expect(
      alertsSection()
        .getByText(/acknowledge the alert/)
        .query()
    ).toBeNull();
  });

  it("says it could not read the face's settings, in place of the wait", async () => {
    await show(undefined, undefined, { settingsFailed: true });

    await expect.element(page.getByTestId("clock-screen-setup-settings-failed")).toBeVisible();
  });

  it("says Seen does not stop the alert, and that sound needs the page open and the screen on", async () => {
    await show({ showAlerts: true, allowMarkSeen: true });

    await expect
      .element(alertsSection().getByText(words("It does not stop the alert.")))
      .toBeVisible();
    await expect
      .element(
        alertsSection().getByText(
          words("plays only while the clock page is open and the screen is on")
        )
      )
      .toBeVisible();
  });

  it("waits for the face's settings before it describes the screen", async () => {
    await show(undefined);

    await expect.element(page.getByRole("textbox", { name: "Clock link" })).toBeVisible();
    expect(page.getByText(/Anyone with this link/).query()).toBeNull();
  });
});
