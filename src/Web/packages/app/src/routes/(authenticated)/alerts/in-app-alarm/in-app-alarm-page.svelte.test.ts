import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
  type EffectiveAlarm,
  type UserAlarmConfiguration,
} from "#lib/api/index.js";
import {
  remoteCommand,
  remoteQuery,
  remoteQueryError,
  updatedBy,
} from "#lib/test-stubs/remote-resource.js";

const urgentDefault: AlarmProfileConfiguration = {
  id: "default-urgentlow",
  name: "Urgent Low",
  overrideQuietHours: true,
  visual: { showEmergencyContacts: true, screenFlash: true },
};
const warningDefault: AlarmProfileConfiguration = {
  id: "default-low",
  name: "Low",
  overrideQuietHours: false,
  visual: { showEmergencyContacts: false },
};
const nightHigh: AlarmProfileConfiguration = {
  id: "night-high",
  name: "Night high",
  overrideQuietHours: false,
  visual: { showEmergencyContacts: false },
};

let config: UserAlarmConfiguration | Error;
let configQuery: ReturnType<typeof remoteQuery<UserAlarmConfiguration>>;
let effective: Record<string, EffectiveAlarm>;
let saveConfigImpl: (arg: unknown) => unknown;
let saveProfileImpl: (arg: unknown) => unknown;

vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  getAlarmConfiguration: () =>
    config instanceof Error
      ? remoteQueryError(config)
      : (configQuery = remoteQuery(() => config as UserAlarmConfiguration)),
  getEffectiveAlarm: ({ urgency }: { urgency: string }) => remoteQuery(() => effective[urgency]),
  saveAlarmConfiguration: remoteCommand((arg) => saveConfigImpl(arg)),
  addOrUpdateAlarmProfile: remoteCommand((arg) => saveProfileImpl(arg)),
}));

import { storeCustomSound } from "#lib/test-stubs/custom-sound.js";
import InAppAlarmPage from "./+page.svelte";
import {
  saveAlarmConfiguration,
  addOrUpdateAlarmProfile,
} from "#lib/api/generated/uiSettings.generated.remote.js";

const baseConfig = (): UserAlarmConfiguration => ({
  enabled: true,
  soundEnabled: true,
  vibrationEnabled: true,
  globalVolume: 80,
  profiles: [nightHigh],
  emergencyContacts: [{ id: "jane", name: "Jane", phone: "555 0100", enabled: true }],
});

const toggle = (name: string) => page.getByRole("switch", { name, exact: true });
const sound = (profileName: string) => page.getByLabelText(`Sound, ${profileName}`);
const missingNotice = "This sound is not on this browser. The default sound plays.";
const pattern = (profileName: string) => page.getByLabelText(`Vibration pattern, ${profileName}`);

describe("alerts/in-app-alarm page", () => {
  const configCalls: unknown[] = [];
  const profileCalls: unknown[] = [];

  beforeEach(() => {
    configCalls.length = 0;
    profileCalls.length = 0;
    config = baseConfig();
    effective = {
      [AlarmUrgency.Urgent]: {
        profile: urgentDefault,
        hasStoredProfile: false,
      },
      [AlarmUrgency.Warning]: {
        profile: warningDefault,
        hasStoredProfile: false,
      },
    };
    saveConfigImpl = (arg) => {
      configCalls.push(arg);
      return arg;
    };
    saveProfileImpl = (arg) => {
      profileCalls.push(arg);
      return arg;
    };
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
  });

  it.each([
    ["In-app alarm", { enabled: false }],
    ["Sound", { soundEnabled: false }],
    ["Vibration", { vibrationEnabled: false }],
  ])("saves the %s switch with the rest of the configuration kept", async (label, change) => {
    await render(InAppAlarmPage, {});

    await page.getByRole("switch", { name: label, exact: true }).click();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toEqual({ ...baseConfig(), ...change });
  });

  it("names no effective alarm in a save and shows no error on the profiles card after it", async () => {
    await render(InAppAlarmPage, {});

    await toggle("Sound").click();
    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    await toggle("Show emergency contacts, Night high").click();
    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));

    expect(updatedBy(saveAlarmConfiguration)).toEqual([]);
    expect(updatedBy(addOrUpdateAlarmProfile)).toEqual([]);
    await expect.element(page.getByText("Profiles", { exact: true })).toBeVisible();
    await expect
      .element(page.getByText("The default profiles did not load"))
      .not.toBeInTheDocument();
    await expect.element(page.getByText("Urgent Low", { exact: true })).toBeVisible();
  });

  it("says the in-app alarm does not show at all when it is off", async () => {
    config = { ...baseConfig(), enabled: false };

    await render(InAppAlarmPage, {});

    await expect.element(page.getByText("The in-app alarm does not show at all.")).toBeVisible();
  });

  it.each([true, false])(
    "says what Sound off does to the alerts of rules, with Sound at %s",
    async (soundEnabled) => {
      config = { ...baseConfig(), soundEnabled };

      await render(InAppAlarmPage, {});

      const note = page.getByText(/This switch is also for the alerts of your rules/);
      await expect.element(note).toMatchTextContent(/critical alerts included/);
      await expect.element(note).toMatchTextContent(/silent in each browser/);
      await expect.element(note).toMatchTextContent(/A critical alert still fills the screen/);
    }
  );

  it("says vibration works with the sound off and that volume 0 is silent", async () => {
    await render(InAppAlarmPage, {});

    await expect.element(page.getByText("Vibration works when the sound is off.")).toBeVisible();
    await expect
      .element(
        page.getByText(
          /0\s+makes\s+the\s+alarm\s+and\s+your\s+alert\s+rules\s+silent,\s+as\s+Sound\s+off\s+does\./
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText("Sound and vibration during Do not disturb").first())
      .toBeVisible();
  });

  it("saves the global volume when the field is committed", async () => {
    await render(InAppAlarmPage, {});

    await page.getByLabelText("Global volume").fill("40");
    await userEvent.tab();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toEqual({ ...baseConfig(), globalVolume: 40 });
  });

  it.each(["101", "-1", "2.5", ""])(
    "refuses the global volume %j and saves nothing",
    async (value) => {
      await render(InAppAlarmPage, {});

      await page.getByLabelText("Global volume").fill(value);
      await userEvent.tab();

      await expect.element(page.getByText("Enter a whole number from 0 to 100.")).toBeVisible();
      expect(configCalls).toHaveLength(0);
    }
  );

  it("adds a contact and keeps the others", async () => {
    await render(InAppAlarmPage, {});

    await page.getByRole("button", { name: "Add contact" }).click();
    await page.getByLabelText("Name").fill("Sam");
    await page.getByLabelText("Phone").fill("555 0199");
    await page.getByRole("button", { name: "Save contact" }).click();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toMatchObject({
      emergencyContacts: [
        { id: "jane", name: "Jane" },
        { name: "Sam", phone: "555 0199", enabled: true },
      ],
    });
  });

  it("asks for a name before it adds a contact", async () => {
    await render(InAppAlarmPage, {});

    await page.getByRole("button", { name: "Add contact" }).click();
    await page.getByRole("button", { name: "Save contact" }).click();

    await expect.element(page.getByText("Enter a name.")).toBeVisible();
    expect(configCalls).toHaveLength(0);
  });

  it("edits a contact in place", async () => {
    await render(InAppAlarmPage, {});

    await page.getByRole("button", { name: "Edit Jane" }).click();
    await page.getByLabelText("Name").fill("Janet");
    await page.getByRole("button", { name: "Save contact" }).click();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toMatchObject({
      emergencyContacts: [{ id: "jane", name: "Janet", phone: "555 0100" }],
    });
  });

  it("saves an edit to the contact it was opened on when the list changes under the form", async () => {
    config = {
      ...baseConfig(),
      emergencyContacts: [
        { id: "jane", name: "Jane", enabled: true },
        { id: "sam", name: "Sam", enabled: true },
      ],
    };
    await render(InAppAlarmPage, {});

    await page.getByRole("button", { name: "Edit Sam" }).click();
    configQuery.withOverride((current) => ({
      ...current,
      emergencyContacts: [{ id: "sam", name: "Sam", enabled: true }],
    }));
    await page.getByLabelText("Name").fill("Samuel");
    await page.getByRole("button", { name: "Save contact" }).click();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toMatchObject({
      emergencyContacts: [{ id: "sam", name: "Samuel" }],
    });
  });

  it("keeps Remove and each contact's switch off while the edit form is open", async () => {
    config = {
      ...baseConfig(),
      emergencyContacts: [
        { id: "jane", name: "Jane", enabled: true },
        { id: "sam", name: "Sam", enabled: true },
      ],
    };
    await render(InAppAlarmPage, {});
    await expect.element(page.getByRole("button", { name: "Remove Jane" })).toBeEnabled();

    await page.getByRole("button", { name: "Edit Sam" }).click();

    await expect.element(page.getByRole("button", { name: "Remove Jane" })).toBeDisabled();
    await expect.element(page.getByRole("button", { name: "Remove Sam" })).toBeDisabled();
    await expect.element(toggle("Offer Jane")).toBeDisabled();
    await expect.element(toggle("Offer Sam")).toBeDisabled();

    await page.getByRole("button", { name: "Cancel" }).click();

    await expect.element(page.getByRole("button", { name: "Remove Jane" })).toBeEnabled();
    await expect.element(toggle("Offer Jane")).toBeEnabled();
  });

  it("offers no Edit for a contact without an id", async () => {
    config = {
      ...baseConfig(),
      emergencyContacts: [{ name: "Pat", enabled: true }],
    };

    await render(InAppAlarmPage, {});

    await expect.element(page.getByText("Pat", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Edit Pat" })).not.toBeInTheDocument();
  });

  it("removes a contact", async () => {
    await render(InAppAlarmPage, {});

    await page.getByRole("button", { name: "Remove Jane" }).click();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toMatchObject({ emergencyContacts: [] });
  });

  it("turns a contact off without removing it", async () => {
    await render(InAppAlarmPage, {});

    await toggle("Offer Jane").click();

    await vi.waitFor(() => expect(configCalls).toHaveLength(1));
    expect(configCalls[0]).toMatchObject({
      emergencyContacts: [{ id: "jane", enabled: false }],
    });
  });

  it("saves the two switches of a stored profile", async () => {
    await render(InAppAlarmPage, {});

    await toggle("Sound and vibration during Do not disturb, Night high").click();
    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({ ...nightHigh, overrideQuietHours: true });

    await toggle("Show emergency contacts, Night high").click();
    await vi.waitFor(() => expect(profileCalls).toHaveLength(2));
    expect(profileCalls[1]).toEqual({
      ...nightHigh,
      visual: { showEmergencyContacts: true },
    });
  });

  it("saves the vibration pattern chosen for a stored profile and shows it once the configuration reloads", async () => {
    saveProfileImpl = (arg) => {
      profileCalls.push(arg);
      configQuery.withOverride((current) => ({
        ...current,
        profiles: [arg as AlarmProfileConfiguration],
      }));
      return arg;
    };
    await render(InAppAlarmPage, {});
    const select = pattern("Night high");
    await expect.element(select).toMatchTextContent("Same as the sound");

    await select.click();
    expect(
      page
        .getByRole("option")
        .elements()
        .map((option) => option.textContent?.trim())
    ).toEqual(["Same as the sound", "Short", "Long", "SOS", "Continuous"]);
    await page.getByRole("option", { name: "Continuous", exact: true }).click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({ ...nightHigh, vibration: { pattern: "continuous" } });
    await expect.element(select).toMatchTextContent("Continuous");
  });

  it("keeps a profile's other vibration settings when it saves a pattern", async () => {
    config = {
      ...baseConfig(),
      profiles: [{ ...nightHigh, vibration: { enabled: false, pattern: "sos" } }],
    };
    await render(InAppAlarmPage, {});
    await expect.element(pattern("Night high")).toMatchTextContent("SOS");

    await pattern("Night high").click();
    await page.getByRole("option", { name: "Long", exact: true }).click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({
      ...nightHigh,
      vibration: { enabled: false, pattern: "long" },
    });
  });

  it("drops a stored custom pattern when a named pattern is chosen, so the chosen one is felt", async () => {
    config = {
      ...baseConfig(),
      profiles: [
        {
          ...nightHigh,
          vibration: { enabled: false, pattern: "sos", customPattern: [50, 50, 50] },
        },
      ],
    };
    await render(InAppAlarmPage, {});
    await expect.element(pattern("Night high")).toMatchTextContent("SOS");

    await pattern("Night high").click();
    await page.getByRole("option", { name: "Long", exact: true }).click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    const saved = profileCalls[0] as AlarmProfileConfiguration;
    expect(saved.vibration).toEqual({ enabled: false, pattern: "long" });
    expect(saved.vibration).not.toHaveProperty("customPattern");
  });

  it("lists the built-in sounds and this browser's custom sounds and saves the one chosen", async () => {
    const custom = await storeCustomSound(`Ding ${crypto.randomUUID()}`);
    await render(InAppAlarmPage, {});

    await sound("Night high").click();
    const options = page
      .getByRole("option")
      .elements()
      .map((option) => option.textContent?.trim());
    expect(options).toEqual(
      expect.arrayContaining(["Urgent Alarm", "Default Alarm", "Soft", custom.name])
    );
    await page.getByRole("option", { name: custom.name, exact: true }).click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({ ...nightHigh, audio: { soundId: custom.id } });
  });

  it("saves the served default as a stored profile with the sound chosen for an urgency without one", async () => {
    await render(InAppAlarmPage, {});

    await sound("Urgent Low").click();
    await page.getByRole("option", { name: "Bell", exact: true }).click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({ ...urgentDefault, audio: { soundId: "bell" } });
  });

  it("says a profile's custom sound is not on this browser, beside that profile", async () => {
    config = {
      ...baseConfig(),
      profiles: [{ ...nightHigh, audio: { soundId: `custom-${crypto.randomUUID()}` } }],
    };
    await render(InAppAlarmPage, {});

    await expect.element(page.getByText(missingNotice)).toBeVisible();
    await expect.element(sound("Night high")).toMatchTextContent("Not on this browser");
  });

  it("says a built-in sound id the player does not hold is not on this browser", async () => {
    config = {
      ...baseConfig(),
      profiles: [{ ...nightHigh, audio: { soundId: "alarm-renamed" } }],
    };
    await render(InAppAlarmPage, {});

    await expect.element(page.getByText(missingNotice)).toBeVisible();
  });

  it("says nothing about a sound that plays on this browser, or about a profile with no sound", async () => {
    const custom = await storeCustomSound(`Kept ${crypto.randomUUID()}`);
    config = {
      ...baseConfig(),
      profiles: [
        { ...nightHigh, audio: { soundId: custom.id } },
        { ...nightHigh, id: "second", name: "Second", audio: { soundId: "chime" } },
        { ...nightHigh, id: "third", name: "Third" },
        { ...nightHigh, id: "gone", name: "Gone", audio: { soundId: "custom-gone-away" } },
      ],
    };
    await render(InAppAlarmPage, {});

    await expect.element(page.getByText(missingNotice)).toBeVisible();
    expect(page.getByText(missingNotice).elements()).toHaveLength(1);
    await expect.element(sound("Night high")).toMatchTextContent(custom.name);
    await expect.element(sound("Gone")).toMatchTextContent("Not on this browser");
  });

  it("saves the served default with the pattern chosen for an urgency without a stored profile", async () => {
    await render(InAppAlarmPage, {});

    await pattern("Urgent Low").click();
    await page.getByRole("option", { name: "Short", exact: true }).click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({ ...urgentDefault, vibration: { pattern: "short" } });
  });

  it("shows a pattern name the page does not offer as the sound's pattern, as the server plays it", async () => {
    config = { ...baseConfig(), profiles: [{ ...nightHigh, vibration: { pattern: "wave" } }] };

    await render(InAppAlarmPage, {});

    await expect.element(pattern("Night high")).toMatchTextContent("Same as the sound");
  });

  it("shows a row for each urgency without a stored profile and saves the served default with the change", async () => {
    await render(InAppAlarmPage, {});

    await expect.element(page.getByText("Urgent Low", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Low", { exact: true })).toBeVisible();

    await toggle("Sound and vibration during Do not disturb, Urgent Low").click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    expect(profileCalls[0]).toEqual({
      ...urgentDefault,
      overrideQuietHours: false,
    });

    await toggle("Show emergency contacts, Low").click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(2));
    expect(profileCalls[1]).toEqual({
      ...warningDefault,
      visual: { showEmergencyContacts: true },
    });
  });

  it("shows one row for a default profile once its save reaches the configuration", async () => {
    saveProfileImpl = (arg) => {
      profileCalls.push(arg);
      configQuery.withOverride((current) => ({
        ...current,
        profiles: [...(current.profiles ?? []), arg as AlarmProfileConfiguration],
      }));
      return arg;
    };
    const errors = vi.spyOn(console, "error").mockImplementation(() => {});
    await render(InAppAlarmPage, {});

    await toggle("Sound and vibration during Do not disturb, Urgent Low").click();

    await vi.waitFor(() => expect(profileCalls).toHaveLength(1));
    await expect.element(page.getByText("Urgent Low", { exact: true })).toBeVisible();
    expect(
      page.getByRole("switch", { name: /Do not disturb, Urgent Low$/ }).elements()
    ).toHaveLength(1);
    await expect.element(page.getByText("Default profile", { exact: true })).toBeVisible();
    expect(errors).not.toHaveBeenCalled();
    errors.mockRestore();
  });

  it("shows no default row for an urgency with a stored profile that is out of schedule", async () => {
    const nightUrgent: AlarmProfileConfiguration = {
      id: "night-urgent",
      name: "Night urgent",
      overrideQuietHours: true,
      visual: { showEmergencyContacts: true },
    };
    config = { ...baseConfig(), profiles: [nightHigh, nightUrgent] };
    effective[AlarmUrgency.Urgent] = {
      profile: urgentDefault,
      hasStoredProfile: true,
    };

    await render(InAppAlarmPage, {});

    await expect.element(page.getByText("Night urgent")).toBeVisible();
    await expect.element(page.getByText("Low", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Urgent Low", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("Default profile", { exact: true })).toBeVisible();
    expect(page.getByRole("switch", { name: /, Urgent Low$/ }).elements()).toHaveLength(0);
  });

  it("shows the values without a way to change them for a reader without alerts.readwrite", async () => {
    pageState.data = { effectivePermissions: ["alerts.read"] };

    await render(InAppAlarmPage, {});

    await expect
      .element(
        page.getByText("You can see these settings but you cannot change them", { exact: false })
      )
      .toBeVisible();
    await expect.element(toggle("In-app alarm")).toBeDisabled();
    await expect.element(toggle("Sound")).toBeDisabled();
    await expect.element(toggle("Vibration")).toBeDisabled();
    await expect.element(page.getByLabelText("Global volume")).toBeDisabled();
    for (const profileName of ["Night high", "Urgent Low", "Low"]) {
      await expect
        .element(toggle(`Sound and vibration during Do not disturb, ${profileName}`))
        .toBeDisabled();
      await expect.element(toggle(`Show emergency contacts, ${profileName}`)).toBeDisabled();
      await expect.element(pattern(profileName)).toBeDisabled();
    }
    await expect.element(toggle("Offer Jane")).toBeDisabled();
    await expect.element(page.getByRole("button", { name: "Edit Jane" })).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Add contact" })).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Remove Jane" })).not.toBeInTheDocument();
    expect(configCalls).toHaveLength(0);
  });

  it("shows the server's reason when a save is refused and keeps the form", async () => {
    saveConfigImpl = () =>
      Promise.reject({
        status: 400,
        body: { message: "The volume is out of range." },
      });

    await render(InAppAlarmPage, {});
    await toggle("Sound").click();

    await expect.element(page.getByText("The volume is out of range.")).toBeVisible();
  });

  it("shows the server's message and no switch when the read fails", async () => {
    config = Object.assign(new Error("db down"), {
      status: 500,
      body: { message: "Failed to retrieve alarm configuration" },
    });

    await render(InAppAlarmPage, {});

    await expect.element(page.getByText("The alarm settings did not load")).toBeVisible();
    await expect.element(page.getByText("Failed to retrieve alarm configuration")).toBeVisible();
    await expect.element(toggle("In-app alarm")).not.toBeInTheDocument();
  });
});
