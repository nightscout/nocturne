import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
  type EffectiveAlarm,
  type UserAlarmConfiguration,
} from "#lib/api/index.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { storeCustomSound } from "#lib/test-stubs/custom-sound.js";

let config: UserAlarmConfiguration;
let effective: Record<string, EffectiveAlarm>;

vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  getAlarmConfiguration: () => remoteQuery(() => config),
  getEffectiveAlarm: ({ urgency }: { urgency: string }) => remoteQuery(() => effective[urgency]),
}));

import SoundsPage from "./+page.svelte";

const profile = (id: string, name: string, soundId?: string): AlarmProfileConfiguration => ({
  id,
  name,
  overrideQuietHours: false,
  visual: { showEmergencyContacts: false },
  audio: soundId ? { soundId } : undefined,
});

const missingNotice = "This sound is not on this browser. The default sound plays.";

describe("alerts/sounds page", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  beforeEach(() => {
    config = { enabled: true, profiles: [] };
    effective = {
      [AlarmUrgency.Urgent]: {
        profile: profile("default-urgentlow", "Urgent Low", "alarm-urgent"),
        hasStoredProfile: false,
      },
      [AlarmUrgency.Warning]: {
        profile: profile("default-low", "Low", "alarm-default"),
        hasStoredProfile: false,
      },
    };
  });

  it("shows the upload control, the custom sounds list and where they are kept", async () => {
    await render(SoundsPage, {});

    await expect.element(page.getByRole("heading", { name: "Sounds" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Upload sound" })).toBeVisible();
    await expect.element(page.getByText("Custom sounds", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Sounds stay in this browser.")).toBeVisible();
  });

  it("says alarm profiles can use the sounds on this browser", async () => {
    await render(SoundsPage, {});

    await expect
      .element(
        page.getByText(
          "Add, play, and delete sounds here. Alarm profiles can use these sounds on this browser."
        )
      )
      .toBeVisible();
    await expect.element(page.getByText(/Alert rules cannot use them/)).not.toBeInTheDocument();
  });

  it("refuses a file over the size limit from the page", async () => {
    await render(SoundsPage, {});

    await page.getByRole("button", { name: "Upload sound" }).click();
    await page.getByLabelText("Audio file").upload(
      new File([new Uint8Array(5 * 1024 * 1024 + 1)], "long.mp3", {
        type: "audio/mpeg",
      })
    );
    await page.getByRole("button", { name: "Upload", exact: true }).click();

    await expect.element(page.getByText("The file is larger than 5 MB")).toBeVisible();
  });

  it("names a profile whose custom sound is not on this browser, with the notice", async () => {
    config = { enabled: true, profiles: [profile("night", "Night high", "custom-gone-away")] };
    await render(SoundsPage, {});

    await expect.element(page.getByText("Night high")).toBeVisible();
    await expect.element(page.getByText(missingNotice)).toBeVisible();
  });

  it("names a profile whose built-in sound id the player does not hold", async () => {
    config = { enabled: true, profiles: [profile("night", "Night high", "alarm-renamed")] };
    await render(SoundsPage, {});

    await expect.element(page.getByText("Night high")).toBeVisible();
    await expect.element(page.getByText(missingNotice)).toBeVisible();
  });

  it("lists no profile whose sound plays on this browser", async () => {
    const custom = await storeCustomSound(`Kept ${crypto.randomUUID()}`);
    config = {
      enabled: true,
      profiles: [
        profile("night", "Night high", custom.id),
        profile("low", "Low alert", "chime"),
        profile("gone", "Gone profile", "custom-gone-away"),
      ],
    };
    await render(SoundsPage, {});

    await expect.element(page.getByText("Gone profile")).toBeVisible();
    expect(page.getByText(missingNotice).elements()).toHaveLength(1);
    await expect.element(page.getByText("Night high")).not.toBeInTheDocument();
    await expect.element(page.getByText("Low alert")).not.toBeInTheDocument();
  });

  it("names the profile once its custom sound is deleted from the page", async () => {
    const custom = await storeCustomSound(`Doomed ${crypto.randomUUID()}`);
    config = { enabled: true, profiles: [profile("night", "Night high", custom.id)] };
    await render(SoundsPage, {});
    await expect.element(page.getByText(missingNotice)).not.toBeInTheDocument();

    await page.getByRole("button", { name: `Delete ${custom.name}` }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Delete" }).click();

    await expect.element(page.getByText(missingNotice)).toBeVisible();
  });
});
