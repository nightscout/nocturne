import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { page as appState } from "$app/state";

interface TherapyFixture {
  profileName: string;
  isDefault?: boolean;
  isExternallyManaged?: boolean;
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
let carbRatioSchedules: {
  profileName: string;
  timestamp?: string;
  entries: { time: string; value: number }[];
}[] = [];
const deleted: string[] = [];

// Hoisted above every declaration in this file, so the factory may only reach out to the
// lazily-read bindings above it.
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  getProfileSummary: () =>
    remoteQuery(() => ({
      therapySettings,
      basalSchedules: [],
      carbRatioSchedules,
      sensitivitySchedules: [],
      targetRangeSchedules: [],
    })),
  setDefaultProfile: () => Promise.resolve(),
  deleteProfileByName: (name: string) => {
    deleted.push(name);
    return Promise.resolve();
  },
  createTargetRangeSchedule: () => Promise.resolve(),
  createCarbRatioSchedule: () => Promise.resolve(),
  getRawMmolSchedules: () => remoteQuery(() => []),
  dismissRawMmolIsf: () => Promise.resolve(),
  getTargetRangeScheduleById: () => remoteQuery(() => undefined),
  getSensitivityScheduleById: () => remoteQuery(() => undefined),
  updateTargetRangeSchedule: () => Promise.resolve(),
  updateSensitivitySchedule: () => Promise.resolve(),
}));

import ProfilePage from "./+page.svelte";

const therapy = (overrides: TherapyFixture): TherapyFixture => ({
  createdAt: "2026-09-01T00:00:00Z",
  units: "mg/dL",
  timezone: "UTC",
  dia: 5,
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
  carbRatioSchedules = [];
  deleted.length = 0;
  (appState.url as URL).search = "";
  (appState.data as { dataSourceLabels?: unknown }).dataSourceLabels = [];
});

describe("settings/profile delete", () => {
  it("offers delete for a profile that is neither active nor the last one", async () => {
    therapySettings = [
      therapy({ profileName: "Default" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    render(ProfilePage, {});

    await expect.element(deleteButton()).toBeEnabled();
  });

  it("blocks deleting the default profile and says why", async () => {
    therapySettings = [
      therapy({ profileName: "Default" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("default");

    render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
    await expect
      .element(page.getByText(/default profile\. Make another profile the default first/))
      .toBeVisible();
  });

  it("blocks deleting the only profile and says why", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true })];

    render(ProfilePage, {});

    await expect.element(deleteButton()).toBeDisabled();
    await expect.element(page.getByText(/only profile\. Deleting it would leave/)).toBeVisible();
  });

  /**
   * The profile the delete exists for is relayed by a connector, so removing the stored copy does
   * not stop it arriving again. Saying so is the difference between a fix and a loop.
   */
  it("warns that a synced profile will be sent again, naming its source", async () => {
    therapySettings = [
      therapy({
        profileName: "Default",
        isExternallyManaged: true,
        enteredBy: "Loop",
        dataSource: "nightscout-connector",
      }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    render(ProfilePage, {});
    await deleteButton().click();

    await expect
      .element(page.getByText(/Nightscout Connector will send this profile again/))
      .toBeVisible();
    await expect.element(page.getByRole("link", { name: /Manage data sources/ })).toBeVisible();
  });

  it("falls back to the entering app when no data source is recorded", async () => {
    therapySettings = [
      therapy({ profileName: "Default", isExternallyManaged: true, enteredBy: "Loop" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    render(ProfilePage, {});
    await deleteButton().click();

    await expect.element(page.getByText(/Loop will send this profile again/)).toBeVisible();
  });

  it("does not warn about re-creation for a profile no source manages", async () => {
    therapySettings = [
      therapy({ profileName: "Manual" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Manual");

    render(ProfilePage, {});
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

    render(ProfilePage, {});
    await deleteButton().click();
    await page.getByRole("button", { name: "Delete profile" }).click();

    await vi.waitFor(() => expect(deleted).toEqual(["Default"]));
  });

  it("shows the newest carb ratio schedule when a profile has edit history", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true })];
    carbRatioSchedules = [
      {
        profileName: "Default",
        timestamp: "2026-01-01T00:00:00Z",
        entries: [{ time: "00:00", value: 12 }],
      },
      {
        profileName: "Default",
        timestamp: "2026-02-01T00:00:00Z",
        entries: [{ time: "00:00", value: 8.5 }],
      },
    ];

    render(ProfilePage, {});

    await expect.element(page.getByText("8.5", { exact: true })).toBeVisible();
    await expect.element(page.getByText("12", { exact: true })).not.toBeInTheDocument();
  });

  it("shows which source a profile was synced from", async () => {
    therapySettings = [
      therapy({ profileName: "Default", dataSource: "nightscout-connector" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    render(ProfilePage, {});

    await expect.element(page.getByText(/Synced from Nightscout Connector/)).toBeVisible();
  });

  it("names the data source by its display name and does not repeat it as the entering app", async () => {
    (appState.data as { dataSourceLabels?: unknown }).dataSourceLabels = [
      { id: "glooko-connector", brandName: "Glooko" },
    ];
    therapySettings = [
      therapy({
        profileName: "Default",
        isExternallyManaged: true,
        enteredBy: "Glooko",
        dataSource: "glooko-connector",
      }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    const { container } = render(ProfilePage, {});

    await expect.element(page.getByText(/Synced from Glooko/)).toBeVisible();
    expect(container.textContent).not.toMatch(/Entered by Glooko/);
    expect(container.textContent).not.toMatch(/glooko-connector/);
  });

  it("names the entering app beside a source that is a different name", async () => {
    therapySettings = [
      therapy({ profileName: "Default", enteredBy: "Loop", dataSource: "nightscout-connector" }),
      therapy({ profileName: "default", isDefault: true }),
    ];
    select("Default");

    render(ProfilePage, {});

    await expect
      .element(page.getByText(/Entered by Loop · Synced from Nightscout Connector/))
      .toBeVisible();
  });

  it("says carbs per hour is not set, with no unit, when the profile has none", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true, carbsHr: undefined })];

    const { container } = render(ProfilePage, {});

    await expect.element(page.getByText("Not set").first()).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Set the carbs absorbed per hour" }).first())
      .toHaveAttribute("href", expect.stringContaining("/settings/patient#carb-absorption-rate"));
    expect(container.textContent).not.toMatch(/-\s*g\/hr/);
    expect(container.textContent).not.toMatch(/undefined|null/);
  });

  it("shows the carbs per hour a profile has, with its unit", async () => {
    therapySettings = [therapy({ profileName: "Default", isDefault: true, carbsHr: 30 })];

    render(ProfilePage, {});

    await expect.element(page.getByText("30 g/hr").first()).toBeVisible();
    expect(page.getByText("Not set").elements()).toHaveLength(0);
  });
});
