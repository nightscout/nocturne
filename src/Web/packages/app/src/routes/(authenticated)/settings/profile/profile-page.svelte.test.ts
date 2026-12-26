import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { page as appState } from "$app/state";

interface TherapyFixture {
  id?: string;
  profileName: string;
  isDefault?: boolean;
  /** Where the server says the profile comes from; entered by hand when left out. */
  source?: "Entered" | "Synced" | "Imported";
  updatedRecently?: boolean;
  /** The app that sends a profile whose version in force was entered here. */
  sentOverBy?: string;
  enteredBy?: string;
  dataSource?: string;
  createdAt?: string;
  units?: string;
  timezone?: string;
  dia?: number;
  carbsHr?: number;
  delay?: number;
}

let therapySettings: TherapyFixture[] = [];
/** The schedules the server lists by kind, newest first; a kind left out has none. */
let schedules: Record<string, { profileName: string; entries: object[] }[]> = {};
/** The insulin action time the server says is in use. */
let actionTime: { source: string; hours?: number; primaryInsulinName?: string } | undefined;
/** What the server names as the default, when it is not the marked profile. */
let namedDefault: { name?: string } | undefined;
/** What the server says of each profile, where a test needs more than the default being refused. */
let standingOverrides: Record<string, Partial<ProfileStanding>> = {};
const madeDefault: string[] = [];
let refuseDelete = false;

const defaultName = () =>
  namedDefault ? namedDefault.name : therapySettings.find((s) => s.isDefault)?.profileName;

const standings = (): ProfileStanding[] =>
  therapySettings.map(({ profileName }) => ({
    profileName,
    deleteRefusal:
      profileName === defaultName()
        ? ProfileDeletionRefusal.DefaultProfile
        : ProfileDeletionRefusal.None,
    canMakeDefault: profileName !== defaultName(),
    ...standingOverrides[profileName],
  }));
const deleted: string[] = [];

// Hoisted above every declaration in this file, so the factory may only reach out to the
// lazily-read bindings above it.
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  getProfileSummary: () =>
    remoteQuery(() => ({
      therapySettings,
      actionTime,
      origins: therapySettings.map(
        ({ profileName, source = "Entered", updatedRecently, enteredBy, sentOverBy }) => ({
          profileName,
          displayName: profileName.split("@@@@@")[0],
          source,
          sourceName: sentOverBy ?? enteredBy,
          valuesEnteredHere: source === "Entered" || sentOverBy !== undefined,
          isEditable: source === "Entered",
          updatedRecently: updatedRecently ?? false,
        })
      ),
      defaultProfileName: defaultName(),
      standings: standings(),
      basalSchedules: [],
      carbRatioSchedules: [],
      sensitivitySchedules: [],
      targetRangeSchedules: [],
      ...schedules,
    })),
  setDefaultProfile: (name: string) => {
    madeDefault.push(name);
    return Promise.resolve();
  },
  deleteProfileByName: (name: string) => {
    if (refuseDelete)
      return Promise.reject({ status: 409, body: { message: "Refused by the server." } });
    deleted.push(name);
    return Promise.resolve();
  },
  editProfile: () => Promise.resolve(),
  copyProfile: () => Promise.resolve(),
  getRawMmolSchedules: () => remoteQuery(() => []),
  dismissRawMmolIsf: () => Promise.resolve(),
  getTargetRangeScheduleById: () => remoteQuery(() => undefined),
  getSensitivityScheduleById: () => remoteQuery(() => undefined),
  updateTargetRangeSchedule: () => Promise.resolve(),
  updateSensitivitySchedule: () => Promise.resolve(),
}));

import { ProfileDeletionRefusal, type ProfileStanding } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import ProfilePage from "./+page.svelte";

const therapy = (overrides: TherapyFixture): TherapyFixture => ({
  createdAt: "2026-09-01T00:00:00Z",
  units: "mg/dL",
  timezone: "UTC",
  dia: 5,
  id: `id-${overrides.profileName}`,
  carbsHr: 20,
  delay: 20,
  ...overrides,
});

// The stub's `url` is branded with the route union, so the query string is edited in
// place rather than swapped for a fresh URL.
/** Selects a profile the way the page does, through the `name` query parameter. */
const select = (name: string) => {
  (appState.url as URL).search = `?name=${encodeURIComponent(name)}`;
};

const deleteButton = () => page.getByRole("button", { name: "Delete", exact: true });

beforeEach(() => {
  therapySettings = [];
  schedules = {};
  glucoseUnits.current = "mg/dl";
  namedDefault = undefined;
  standingOverrides = {};
  refuseDelete = false;
  madeDefault.length = 0;
  actionTime = undefined;
  deleted.length = 0;
  (appState.url as URL).search = "";
  (appState.data as { dataSourceLabels?: unknown }).dataSourceLabels = [];
  permissions(["*"]);
});

const permissions = (scopes: string[]) => {
  (appState.data as { effectivePermissions?: string[] }).effectivePermissions = scopes;
};

const CHANGES = /^(Edit |Set (a|the) (carb ratio|insulin|basal|target))/;
const copyButton = () => page.getByRole("button", { name: "Copy to my own profile" });

describe("settings/profile names", () => {
  it("shows a profile AAPS named after a switch without the suffix, and links and deletes it by its full name", async () => {
    const full = "Base (90%)@@@@@1700000000000 (90%)";
    therapySettings = [
      therapy({ profileName: "Mine", isDefault: true }),
      therapy({ profileName: full, source: "Synced" }),
    ];
    select(full);

    await render(ProfilePage, {});

    const card = page.getByRole("link", { name: /Base \(90%\)/ });
    await expect
      .element(card)
      .toHaveAttribute("href", expect.stringContaining(encodeURIComponent(full)));
    expect(document.body.textContent).toContain("Base (90%)");
    expect(document.body.textContent).not.toContain("@@@@@");

    await deleteButton().click();
    await expect.element(page.getByText("Delete the profile “Base (90%)”?")).toBeVisible();
    await page.getByRole("button", { name: "Delete profile" }).click();
    await expect.poll(() => deleted).toEqual([full]);
  });
});

describe("settings/profile editing", () => {
  it("offers every value of a hand-entered profile, and no copy", async () => {
    therapySettings = [therapy({ profileName: "Mine", isDefault: true })];

    await render(ProfilePage, {});

    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeVisible();
    expect(page.getByRole("button", { name: CHANGES }).elements()).toHaveLength(5);
    expect(copyButton().elements()).toHaveLength(0);
    expect(page.getByTestId("profile-read-only").elements()).toHaveLength(0);
  });

  it.each([
    ["Synced", "Loop", /Managed by Loop.*Change these settings in Loop/],
    [
      "Synced",
      undefined,
      /Managed by another app.*Change these settings in the app that sent them/,
    ],
    ["Imported", undefined, /Imported from Nightscout.*copy the profile/],
  ] as const)(
    "offers no change of a %s profile from %s, and a copy instead",
    async (source, enteredBy, text) => {
      therapySettings = [therapy({ profileName: "Default", isDefault: true, source, enteredBy })];

      await render(ProfilePage, {});

      await expect.element(page.getByTestId("profile-read-only")).toMatchTextContent(text);
      expect(page.getByRole("button", { name: CHANGES }).elements()).toHaveLength(0);
      await copyButton().click();
      await expect.element(page.getByRole("radio", { name: /^Yes/ })).toBeChecked();
    }
  );

  it.each([
    ["the profile itself", { updatedRecently: true }, {}],
    ["the default profile", {}, { updatedRecently: true }],
  ])("does not offer the copy as default while %s had a recent update", async (_, own, other) => {
    therapySettings = [
      therapy({ profileName: "Old", source: "Synced", ...own }),
      therapy({ profileName: "Loop", source: "Synced", isDefault: true, ...other }),
    ];
    select("Old");

    await render(ProfilePage, {});
    await copyButton().click();

    await expect.element(page.getByTestId("copy-not-default")).toBeVisible();
    expect(page.getByRole("radio").elements()).toHaveLength(0);
  });

  it("offers neither a change nor a copy to a reader who cannot write therapy settings", async () => {
    permissions(["therapy.read"]);
    therapySettings = [
      therapy({ profileName: "Mine" }),
      therapy({ profileName: "Loop", source: "Synced", isDefault: true }),
    ];
    const view = await render(ProfilePage, {});
    await expect.element(page.getByTestId("profile-read-only")).toBeVisible();
    expect(copyButton().elements()).toHaveLength(0);
    await view.unmount();

    select("Mine");
    await render(ProfilePage, {});
    await expect.element(page.getByText("No carb ratio set")).toBeVisible();
    await expect.element(page.getByText("You can see this page but not change it.")).toBeVisible();
    expect(page.getByRole("button", { name: CHANGES }).elements()).toHaveLength(0);
  });

  it.each([
    ["Synced", "Loop", /Loop manages these settings\./],
    ["Synced", undefined, /The app that sent it manages these settings\./],
    ["Imported", undefined, /An app possibly manages these\s+settings\./],
  ] as const)(
    "tells a reader of a %s profile from %s who manages it, not to copy it",
    async (source, enteredBy, text) => {
      permissions(["therapy.read"]);
      therapySettings = [therapy({ profileName: "Default", isDefault: true, source, enteredBy })];

      await render(ProfilePage, {});

      const notice = page.getByTestId("profile-read-only");
      await expect.element(notice).toMatchTextContent(text);
      await expect.element(notice).not.toMatchTextContent(/copy the profile/);
    }
  );

  it("shows the profile's insulin action time beside the one of the primary insulin in use", async () => {
    therapySettings = [therapy({ profileName: "Mine", isDefault: true, dia: 4 })];
    actionTime = { source: "PrimaryInsulin", hours: 5.5, primaryInsulinName: "Fiasp" };

    await render(ProfilePage, {});

    const card = page.getByTestId("profile-action-time");
    await expect.element(card).toMatchTextContent(/4 hours/);
    await expect.element(card).toMatchTextContent(/action time of Fiasp, 5\.5 hours/);
  });

  it("opens one editor at a time, so a save cannot make the person's other edit out of date", async () => {
    therapySettings = [therapy({ profileName: "Mine", isDefault: true })];
    await render(ProfilePage, {});

    await page.getByRole("button", { name: "Set the basal rates" }).click();
    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeDisabled();

    await page.getByRole("button", { name: "Cancel" }).click();
    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeEnabled();
  });

  it("says when the values of an app's profile are the ones entered here", async () => {
    therapySettings = [
      therapy({
        profileName: "Default",
        isDefault: true,
        source: "Synced",
        dataSource: "manual",
        sentOverBy: "Loop",
      }),
    ];
    await render(ProfilePage, {});

    await expect
      .element(page.getByTestId("profile-read-only"))
      .toMatchTextContent(/Managed by Loop/);
    await expect.element(page.getByTestId("profile-values-entered-here")).toBeVisible();
    expect(page.getByText(/Manual/).elements()).toHaveLength(0);
  });

  it("sends an owner with no profile to enter one", async () => {
    await render(ProfilePage, {});

    await expect
      .element(page.getByRole("link", { name: "Enter a profile" }))
      .toHaveAttribute("href", "/setup/therapy");
  });
});

describe("settings/profile for a reader", () => {
  it.each([
    ["the default profile", "Default"],
    ["another profile", "Weekend"],
  ])("offers no write action with therapy.read on %s", async (_, selected) => {
    permissions(["therapy.read"]);
    therapySettings = [
      therapy({ profileName: "Default", isDefault: true, carbsHr: undefined }),
      therapy({ profileName: "Weekend", carbsHr: undefined }),
    ];
    select(selected);

    await render(ProfilePage, {});

    await expect.element(page.getByText("Select a profile to view its settings.")).toBeVisible();
    await expect.element(page.getByText("Default", { exact: true }).first()).toBeVisible();
    await expect.element(page.getByText("Not set").first()).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
    expect(page.getByText(/delete this one/).elements()).toHaveLength(0);
    expect(
      page.getByRole("link", { name: "Set the carbs absorbed per hour" }).elements()
    ).toHaveLength(0);
  });

  it("offers a writer the default, the switch and the delete", async () => {
    permissions(["therapy.readwrite"]);
    therapySettings = [
      therapy({ profileName: "Default", isDefault: true }),
      therapy({ profileName: "Weekend" }),
    ];
    select("Weekend");

    await render(ProfilePage, {});

    await expect.element(page.getByRole("button", { name: "Make default" })).toBeVisible();
    expect(page.getByRole("button", { name: "Switch…" }).elements()).toHaveLength(3);
    await expect.element(deleteButton()).toBeEnabled();
  });
});

describe("settings/profile default", () => {
  it.each([
    ["no profile has the mark", {}],
    ["another profile has the mark", { isDefault: true }],
  ])("opens and marks the profile the server names when %s", async (_, first) => {
    therapySettings = [
      therapy({ profileName: "Weekend", carbsHr: 11, ...first }),
      therapy({ profileName: "Night", carbsHr: 22 }),
    ];
    namedDefault = { name: "Night" };

    await render(ProfilePage, {});

    await expect.element(page.getByText("22 g/hr").first()).toBeVisible();
    expect(page.getByText("11 g/hr").elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Make default" }).elements()).toHaveLength(1);
    await expect
      .element(page.getByRole("link", { name: /Night/ }).getByText("Default", { exact: true }))
      .toBeVisible();
    await expect.element(deleteButton()).toBeDisabled();
  });

  it("opens the exact name, not a differently-cased one", async () => {
    therapySettings = [
      therapy({ profileName: "Night", carbsHr: 11 }),
      therapy({ profileName: "night", carbsHr: 22 }),
    ];
    namedDefault = { name: "night" };

    await render(ProfilePage, {});

    await expect.element(page.getByText("22 g/hr").first()).toBeVisible();
    expect(page.getByText("11 g/hr").elements()).toHaveLength(0);
  });

  it("opens no profile and lists them when the server names none", async () => {
    therapySettings = [therapy({ profileName: "Night", isDefault: true, carbsHr: 11 })];
    namedDefault = {};

    await render(ProfilePage, {});

    await expect.element(page.getByText("Select a profile to view its settings.")).toBeVisible();
    await expect.element(page.getByRole("link", { name: /Night/ })).toBeVisible();
    expect(page.getByText("11 g/hr").elements()).toHaveLength(0);
    expect(deleteButton().elements()).toHaveLength(0);
  });
});

describe("settings/profile selection", () => {
  const twoVersionsOfEach = () => {
    therapySettings = [
      therapy({ id: "day-2", profileName: "Day", isDefault: true, carbsHr: 11 }),
      therapy({ id: "night-2", profileName: "Night", carbsHr: 22 }),
      therapy({ id: "day-1", profileName: "Day", isDefault: true, carbsHr: 33 }),
      therapy({ id: "night-1", profileName: "Night", carbsHr: 44 }),
    ];
  };

  it.each([
    ["basal rates", "basalSchedules", { value: 0.5 }],
    ["carb ratios", "carbRatioSchedules", { value: 12 }],
    ["insulin sensitivity", "sensitivitySchedules", { value: 54 }],
    ["target range", "targetRangeSchedules", { low: 95, high: 125 }],
  ])("shows the newest %s of the selected profile", async (_, kind, newest) => {
    twoVersionsOfEach();
    const version = (profileName: string, entry: object) => ({
      profileName,
      entries: [{ time: "00:00", ...entry }],
    });
    const other = { value: 1, low: 1, high: 1 };
    schedules = {
      [kind]: [
        version("Day", other),
        version("Night", newest),
        version("Day", other),
        version("Night", other),
      ],
    };
    select("Night");

    await render(ProfilePage, {});

    await expect.element(page.getByRole("table")).toBeVisible();
    const shown = page.getByRole("row").nth(1).getByRole("cell").elements();
    expect(shown.map((cell) => cell.textContent?.trim())).toEqual([
      "00:00",
      ...Object.values(newest).map(String),
    ]);
  });

  it("reads the newest settings of the selected profile", async () => {
    twoVersionsOfEach();
    select("Night");

    await render(ProfilePage, {});

    await expect.element(page.getByText("22 g/hr").first()).toBeVisible();
    expect(page.getByText(/(11|33|44) g\/hr/).elements()).toHaveLength(0);
  });

  it("switches to the profile whose button was pressed, not to the default or the selected one", async () => {
    therapySettings = [
      therapy({ profileName: "Day", isDefault: true }),
      therapy({ profileName: "Night" }),
      therapy({ profileName: "Weekend" }),
    ];
    select("Weekend");
    await render(ProfilePage, {});

    await page
      .getByRole("link", { name: /Night/ })
      .getByRole("button", { name: "Switch…" })
      .click();

    await expect.element(page.getByRole("heading", { name: "Switch to Night" })).toBeVisible();
  });
});

describe("settings/profile delete", () => {
  it("offers delete for a profile that is neither active nor the last one", async () => {
    therapySettings = [
      therapy({ profileName: "Default" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeEnabled();
  });

  it("blocks deleting the default profile and says why", async () => {
    therapySettings = [
      therapy({ profileName: "Default" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("default");

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
    await expect
      .element(page.getByText(/default profile\. Make another profile the default first/))
      .toBeVisible();
  });

  it("blocks deleting the only profile and says why", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true })];
    standingOverrides = { Default: { deleteRefusal: ProfileDeletionRefusal.OnlyProfile } };

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
    await expect
      .element(page.getByText(/only profile\. Add or sync another profile first/))
      .toBeVisible();
  });

  it("follows the server's answer, not the mark on the profile", async () => {
    therapySettings = [
      therapy({ profileName: "Day" }),
      therapy({ profileName: "Night", isDefault: true }),
    ];
    namedDefault = { name: "Day" };
    select("Night");

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeEnabled();
  });

  it("says until when a planned default stays", async () => {
    therapySettings = [
      therapy({ profileName: "Day", isDefault: true }),
      therapy({ profileName: "Night" }),
    ];
    namedDefault = { name: "Day" };
    standingOverrides = {
      Night: {
        deleteRefusal: ProfileDeletionRefusal.DefaultPlanned,
        defaultUntil: "2027-02-09T12:00:00Z",
      },
    };
    select("Night");

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
    await expect
      .element(page.getByText(/later start date.*cannot delete this profile before Feb 9, 2027/))
      .toBeVisible();
  });

  it("says when a profile becomes the default, and lets the current default be kept", async () => {
    therapySettings = [
      therapy({ profileName: "Day" }),
      therapy({ profileName: "Night", isDefault: true }),
    ];
    namedDefault = { name: "Day" };
    standingOverrides = {
      Day: { canMakeDefault: true },
      Night: {
        deleteRefusal: ProfileDeletionRefusal.DefaultLater,
        defaultFrom: "2027-01-05T12:00:00Z",
      },
    };
    select("Night");

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
    await expect
      .element(page.getByText(/becomes your default profile on .*2027.*Make another profile/))
      .toBeVisible();
    await page.getByRole("button", { name: "Keep as default" }).click();
    await vi.waitFor(() => expect(madeDefault).toEqual(["Day"]));
  });

  it("does not offer a delete when the server says nothing of the profile", async () => {
    therapySettings = [
      therapy({ profileName: "Day", isDefault: true }),
      therapy({ profileName: "Night" }),
    ];
    standingOverrides = { Night: { deleteRefusal: undefined } };
    select("Night");

    await render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
  });

  it("shows the server's reason when the delete is refused after all", async () => {
    therapySettings = [
      therapy({ profileName: "Day", isDefault: true }),
      therapy({ profileName: "Night" }),
    ];
    select("Night");
    refuseDelete = true;

    await render(ProfilePage, {});
    await deleteButton().click();
    await page.getByRole("button", { name: "Delete profile" }).click();

    await expect.element(page.getByText("Refused by the server.")).toBeVisible();
    expect(deleted).toEqual([]);
  });

  /**
   * The profile the delete exists for is relayed by a connector, so removing the stored copy does
   * not stop it arriving again. Saying so is the difference between a fix and a loop.
   */
  it("warns that a synced profile will be sent again, naming its source", async () => {
    therapySettings = [
      therapy({
        profileName: "Default",
        source: "Synced",
        enteredBy: "Loop",
        dataSource: "nightscout-connector",
      }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    await render(ProfilePage, {});
    await deleteButton().click();

    await expect
      .element(page.getByText(/Nightscout Connector will send this profile again/))
      .toBeVisible();
    await expect.element(page.getByRole("link", { name: /Manage data sources/ })).toBeVisible();
  });

  it("falls back to the entering app when no data source is recorded", async () => {
    therapySettings = [
      therapy({ profileName: "Default", source: "Synced", enteredBy: "Loop" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    await render(ProfilePage, {});
    await deleteButton().click();

    await expect.element(page.getByText(/Loop will send this profile again/)).toBeVisible();
  });

  it("does not warn about re-creation for a profile no source manages", async () => {
    therapySettings = [
      therapy({ profileName: "Manual" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Manual");

    await render(ProfilePage, {});
    await deleteButton().click();

    await expect.element(page.getByText(/Delete the profile/)).toBeVisible();
    expect(page.getByText(/will send this profile again/).elements()).toHaveLength(0);
  });

  it("deletes the exact name it was shown, not a differently-cased one", async () => {
    therapySettings = [
      therapy({ profileName: "Default" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    await render(ProfilePage, {});
    await deleteButton().click();
    await page.getByRole("button", { name: "Delete profile" }).click();

    await vi.waitFor(() => expect(deleted).toEqual(["Default"]));
  });

  it("shows which source a profile was synced from", async () => {
    therapySettings = [
      therapy({ profileName: "Default", source: "Synced", dataSource: "nightscout-connector" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    await render(ProfilePage, {});

    await expect.element(page.getByText(/Synced from Nightscout Connector/)).toBeVisible();
  });

  it("names the data source by its display name and does not repeat it as the entering app", async () => {
    (appState.data as { dataSourceLabels?: unknown }).dataSourceLabels = [
      { id: "glooko-connector", brandName: "Glooko" },
    ];
    therapySettings = [
      therapy({
        profileName: "Default",
        source: "Synced",
        enteredBy: "Glooko",
        dataSource: "glooko-connector",
      }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    const { container } = await render(ProfilePage, {});

    await expect.element(page.getByText(/Synced from Glooko/)).toBeVisible();
    expect(container.textContent).not.toMatch(/Entered by Glooko/);
    expect(container.textContent).not.toMatch(/glooko-connector/);
  });

  it("names the entering app beside a source that is a different name", async () => {
    therapySettings = [
      therapy({
        profileName: "Default",
        source: "Synced",
        enteredBy: "Loop",
        dataSource: "nightscout-connector",
      }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    await render(ProfilePage, {});

    await expect
      .element(page.getByText(/Entered by Loop · Synced from Nightscout Connector/))
      .toBeVisible();
  });

  it("says carbs per hour is not set, with no unit, when the profile has none", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true, carbsHr: undefined })];

    const { container } = await render(ProfilePage, {});

    await expect.element(page.getByText("Not set").first()).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Set the carbs absorbed per hour" }).first())
      .toHaveAttribute("href", expect.stringContaining("/settings/patient#carb-absorption-rate"));
    expect(container.textContent).not.toMatch(/-\s*g\/hr/);
    expect(container.textContent).not.toMatch(/undefined|null/);
  });

  it("shows the carbs per hour a profile has, with its unit", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true, carbsHr: 30 })];

    await render(ProfilePage, {});

    await expect.element(page.getByText("30 g/hr").first()).toBeVisible();
    expect(page.getByText("Not set").elements()).toHaveLength(0);
  });
});
