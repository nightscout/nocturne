import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

// Only the wizard's own navigation is under test; every step body it can reach is stood down.
const { markSetupComplete } = vi.hoisted(() => ({ markSetupComplete: vi.fn() }));
vi.mock("./setup.remote", () => ({ markSetupComplete }));
const { completeOnboarding } = vi.hoisted(() => ({ completeOnboarding: vi.fn() }));
vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({ completeOnboarding }));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: vi.fn(() => Promise.resolve()),
}));
vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getEngineHost: () => ({ ready: true, booting: null }),
}));
const migrationHistory = vi.hoisted(() => ({
  jobs: [] as { id: string; state: MigrationJobState }[],
}));
vi.mock("#lib/api/generated/migrations.generated.remote.js", () => ({
  getHistory: () => remoteQuery(() => migrationHistory.jobs),
  startFromConnector: vi.fn(),
}));
const relationship = vi.hoisted(() => ({
  stored: {} as { relationship?: string; patientName?: string },
  set: vi.fn(),
}));
const unitsAnswer = vi.hoisted(() => ({
  stored: {} as {
    glucoseUnits?: string;
    timezone?: string;
    nightscout?: { displayUnits?: string; profileUnits?: string; profileTimezone?: string };
    nightscoutUnavailable?: boolean;
  },
  asked: [] as unknown[],
  set: vi.fn(),
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => relationship.stored),
  setPatientRelationship: relationship.set,
  getUnitsAndTimezone: (args: unknown) => {
    unitsAnswer.asked.push(args);
    return remoteQuery(() => unitsAnswer.stored);
  },
  setUnitsAndTimezone: unitsAnswer.set,
}));
const { applyPreferences } = vi.hoisted(() => ({ applyPreferences: vi.fn() }));
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  applyPreferences,
}));
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getServicesOverview: () => remoteQuery(() => null),
  getActiveDataSources: () => remoteQuery(() => [{ sourceType: "xdrip" }]),
  getUploaderSetup: () => remoteQuery(() => ({ baseUrl: "https://demo.example" })),
}));
vi.mock("#lib/api/generated/configurations.generated.remote.js", () => ({
  getAllConnectorStatus: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  create: vi.fn().mockResolvedValue({ token: "noc_created" }),
}));
const { emptyStub } = vi.hoisted(() => ({
  emptyStub: async () => ({
    default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
  }),
}));
vi.mock("./steps/TenantIdentity.svelte", emptyStub);
vi.mock("./steps/AccountCreation.svelte", async () => ({
  default: (await import("#lib/test-stubs/AccountCreation.test-stub.svelte")).default,
}));
vi.mock("./steps/NightscoutConnect.svelte", async () => ({
  default: (await import("#lib/test-stubs/Complete.test-stub.svelte")).default,
}));
vi.mock("./steps/ImportProgress.svelte", async () => ({
  default: (await import("#lib/test-stubs/ImportProgress.test-stub.svelte")).default,
}));
vi.mock("#lib/components/connectors/DataSourceSelectionView.svelte", async () => ({
  default: (await import("#lib/test-stubs/DataSourceSelection.test-stub.svelte")).default,
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetupComplete.test-stub.svelte")).default,
}));

import { startFromConnector } from "#lib/api/generated/migrations.generated.remote.js";
import { goto } from "$app/navigation";
import { MigrationJobState } from "#lib/api/index.js";
import { page as appPage } from "$app/state";
import { registerCodesOnScreen } from "#lib/components/auth/unsaved-sign-in.js";
import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { writePlan } from "#lib/setup-plan/plan-storage.js";
import SetupPage from "./SetupWizard.svelte";
import SetupRoute from "./+page@.svelte";

const freshCard = () => page.getByRole("radio", { name: /Start with a blank slate/ });
const migrationCard = () => page.getByRole("radio", { name: /Migrate .*Nightscout data/ });
const continueButton = () => page.getByRole("button", { name: "Continue", exact: true });
const skipButton = () => page.getByRole("button", { name: "Skip for now" });

async function renderAtPath() {
  await render(SetupPage);
  await skipButton().click();
  await expect.element(freshCard()).toBeVisible();
}

/** The step's own artwork: the choice cards' wash artwork is never given an autoplay. */
async function stepArtwork() {
  const find = () => document.querySelector('[data-testid="artwork"][data-autoplay]');
  await vi.waitFor(() => expect(find()).not.toBeNull());
  return page.elementLocator(find()!);
}

const sendingCopy = () => page.getByText(/Choose a cloud service/);
const unitsHeading = () => page.getByRole("heading", { name: /Glucose units and time/ });

/** Past the path step on the fresh path, and past the units step without answering it. */
async function skipToDataSource() {
  await continueButton().click();
  await expect.element(unitsHeading()).toBeVisible();
  await skipButton().click();
}

// The step list in the side rail only shows from the md breakpoint up.
beforeEach(async () => {
  await page.viewport(1280, 900);
  sessionStorage.clear();
  appPage.url = new URL("http://localhost/setup");
  appPage.data = {};
  migrationHistory.jobs = [];
  relationship.stored = {};
  relationship.set.mockReset().mockImplementation(async (answer) => answer);
  unitsAnswer.stored = { glucoseUnits: "mmol" };
  unitsAnswer.asked = [];
  unitsAnswer.set.mockReset();
  applyPreferences.mockReset();
  completeOnboarding.mockReset().mockResolvedValue({ success: true });
});

describe("setup who-for step", () => {
  it("asks who Nocturne is for first, as a named radio group", async () => {
    await render(SetupPage);

    const group = page.getByRole("radiogroup", { name: /Who is Nocturne for/ });
    await expect.element(group).toBeVisible();
    expect(group.getByRole("radio").elements()).toHaveLength(3);
    await expect.element(page.getByText("Step 1 of 6")).toBeVisible();
    await expect.element(await stepArtwork()).toHaveAttribute("data-artwork", "people-group");
  });

  it("paints the step's artwork inside the card, and folds the step list away on a phone", async () => {
    await page.viewport(360, 800);
    await render(SetupPage);

    await expect.element(await stepArtwork()).toBeVisible();
    expect(document.querySelector("section [data-testid=artwork]")).not.toBeNull();
    await expect
      .element(page.getByRole("button", { name: "Finish", exact: true }))
      .not.toBeInTheDocument();
    await expect.element(page.getByText("Step 1 of 6")).toBeVisible();
  });

  it("asks the patient's name only for someone else", async () => {
    await render(SetupPage);
    const name = page.getByLabelText("What is their name?");

    await page.getByRole("radio", { name: /^Me/ }).click();
    await expect.element(name).not.toBeInTheDocument();

    await page.getByRole("radio", { name: /Someone I care for/ }).click();
    await expect.element(name).toBeVisible();

    await page.getByRole("radio", { name: /setting it up for someone else/ }).click();
    await expect.element(name).toBeVisible();
  });

  it.each([
    ["Someone I care for", "Caregiver"],
    ["setting it up for someone else", "Helper"],
  ])("saves %s with the name and speaks of them by it", async (label, value) => {
    await render(SetupPage);

    await page.getByRole("radio", { name: new RegExp(label) }).click();
    await page.getByLabelText("What is their name?").fill(" Sam ");
    await continueButton().click();

    expect(relationship.set).toHaveBeenCalledWith({ relationship: value, patientName: "Sam" });
    await skipToDataSource();
    await expect.element(sendingCopy()).toMatchTextContent(/sending Sam's glucose/);
  });

  it("speaks to the patient when it is for me", async () => {
    await render(SetupPage);

    await page.getByRole("radio", { name: /^Me/ }).click();
    await continueButton().click();

    expect(relationship.set).toHaveBeenCalledWith({ relationship: "Self", patientName: undefined });
    await skipToDataSource();
    await expect.element(sendingCopy()).toMatchTextContent(/sending your glucose/);
  });

  it("stays neutral and saves nothing when skipped", async () => {
    await render(SetupPage);

    await page.getByRole("radio", { name: /Someone I care for/ }).click();
    await skipButton().click();
    await skipToDataSource();

    expect(relationship.set).not.toHaveBeenCalled();
    await expect.element(sendingCopy()).toMatchTextContent(/sending the glucose/);
  });

  it("keeps the tenant's earlier answer", async () => {
    relationship.stored = { relationship: "Caregiver", patientName: "Sam" };
    await render(SetupPage);

    await expect
      .element(page.getByRole("radio", { name: /Someone I care for/ }))
      .toHaveAttribute("aria-checked", "true");
    await expect.element(page.getByLabelText("What is their name?")).toHaveValue("Sam");
  });

  it("saves a changed name under the stored answer", async () => {
    relationship.stored = { relationship: "Caregiver", patientName: "Sam" };
    await render(SetupPage);

    await page.getByLabelText("What is their name?").fill("Alex");
    await continueButton().click();

    expect(relationship.set).toHaveBeenCalledWith({
      relationship: "Caregiver",
      patientName: "Alex",
    });
    await expect
      .element(page.getByRole("radio", { name: /Migrate Alex's Nightscout data/ }))
      .toBeVisible();
  });

  it("does not save the stored answer again", async () => {
    relationship.stored = { relationship: "Helper", patientName: "Sam" };
    await render(SetupPage);

    await expect.element(page.getByLabelText("What is their name?")).toHaveValue("Sam");
    await continueButton().click();

    expect(relationship.set).not.toHaveBeenCalled();
    await expect.element(page.getByText("Step 2 of 6")).toBeVisible();
  });

  it("stays on the step when the answer cannot be saved", async () => {
    relationship.set.mockRejectedValueOnce(new Error("boom"));
    await render(SetupPage);

    await page.getByRole("radio", { name: /^Me/ }).click();
    await continueButton().click();

    await expect.element(page.getByText("Step 1 of 6")).toBeVisible();
    await expect.element(page.getByRole("alert")).toBeVisible();
  });
});

describe("setup path step", () => {
  it("starts on the fresh path", async () => {
    await renderAtPath();

    await expect.element(freshCard()).toHaveAttribute("aria-checked", "true");
    await expect.element(page.getByText("Fresh start", { exact: true })).toBeVisible();
  });

  it("stays on the path step when a card is selected", async () => {
    await renderAtPath();

    await migrationCard().click();

    await expect.element(migrationCard()).toHaveAttribute("aria-checked", "true");
    await expect.element(page.getByText("Step 2 of 6")).toBeVisible();
    await expect.element(page.getByText("Nightscout migration", { exact: true })).toBeVisible();
  });

  it("advances along the chosen path on Continue", async () => {
    await renderAtPath();

    await migrationCard().click();
    await continueButton().click();

    await expect.element(page.getByText("Step 3 of 6")).toBeVisible();
    await expect.element(page.getByText("Nightscout migration", { exact: true })).toBeVisible();
    await expect.element(migrationCard()).not.toBeInTheDocument();
  });

  it("advances the fresh path to its data source step", async () => {
    await renderAtPath();

    await skipToDataSource();

    await expect
      .element(page.getByRole("heading", { name: /Connect a data source/ }))
      .toBeVisible();
  });

  it("keeps the chosen path when going back", async () => {
    await renderAtPath();

    await migrationCard().click();
    await continueButton().click();
    await page.getByRole("button", { name: "Back" }).click();

    await expect.element(migrationCard()).toHaveAttribute("aria-checked", "true");
    await expect.element(freshCard()).toHaveAttribute("aria-checked", "false");
  });
});

describe("setup chrome", () => {
  beforeEach(() => markSetupComplete.mockClear());

  it("follows the person's theme instead of forcing dark", async () => {
    const { container } = await render(SetupPage);

    await skipButton().click();
    await expect.element(freshCard()).toBeVisible();
    expect(container.querySelector(".dark")).toBeNull();
  });

  it("shows each step's artwork beside it", async () => {
    await renderAtPath();

    await vi.waitFor(() =>
      expect(document.querySelector("[data-choice-wash] [data-testid=artwork]")).not.toBeNull()
    );
    await expect.element(await stepArtwork()).toHaveAttribute("data-artwork", "crescent-moon");

    await continueButton().click();

    await expect.element(await stepArtwork()).toHaveAttribute("data-artwork", "world-globe");

    await skipButton().click();

    await expect.element(await stepArtwork()).toHaveAttribute("data-artwork", "plug");
  });

  // Leaving marks onboarding complete on the server, but nothing past the
  // steps actually finished is set up, so the control must not say otherwise.
  it("offers an exit that claims nothing was saved", async () => {
    await render(SetupPage);

    await expect.element(page.getByRole("button", { name: /Save/ })).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Exit setup" }).click();

    expect(markSetupComplete).toHaveBeenCalledOnce();
  });

  it("has no action on the data source step that pretends to save", async () => {
    await renderAtPath();

    await skipToDataSource();

    await expect
      .element(page.getByRole("heading", { name: /Connect a data source/ }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Save and continue" }))
      .not.toBeInTheDocument();
  });

  it("goes to the last step from an app that sends data, and says so", async () => {
    await renderAtPath();
    await skipToDataSource();

    await page.getByRole("button", { name: "Stub: choose xdrip" }).click();
    await page.getByRole("button", { name: "Continue to the last step" }).click();

    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "You are in." })).toBeVisible();
  });
});

describe("setup import step", () => {
  async function reachImport() {
    await renderAtPath();
    await migrationCard().click();
    await continueButton().click();
    await skipButton().click();
    await expect.element(unitsHeading()).toBeVisible();
    await skipButton().click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
  }

  it("blocks leaving while the import runs", async () => {
    await reachImport();

    await expect.element(continueButton()).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Skip for now" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Back" })).not.toBeInTheDocument();

    await expect.element(page.getByRole("button", { name: "Finish" })).toBeDisabled();
    await page.getByRole("button", { name: "Choose your path" }).click();

    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
  });

  it("offers Continue once the import has settled", async () => {
    await reachImport();

    await page.getByRole("button", { name: "Stub: settle" }).click();
    await continueButton().click();

    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
  });

  // /setup is still the core until the server records it complete, so going there would land
  // back on this step with nothing to show for the click.
  it("stays on the finish to retry when completing setup is not recorded", async () => {
    vi.mocked(goto).mockClear();
    completeOnboarding.mockRejectedValue(new Error("no answer"));
    markSetupComplete.mockReset().mockResolvedValueOnce({ success: true, completed: false });
    await reachImport();
    await page.getByRole("button", { name: "Stub: settle" }).click();
    await continueButton().click();
    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
    await expect.element(page.getByTestId("finish-failed")).toBeVisible();
    expect(markSetupComplete).not.toHaveBeenCalled();

    await continueButton().click();

    await expect.poll(() => markSetupComplete.mock.calls.length).toBe(1);
    expect(goto).not.toHaveBeenCalled();
    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();

    markSetupComplete.mockResolvedValueOnce({ success: true, completed: true });
    await continueButton().click();

    await expect.poll(() => vi.mocked(goto).mock.calls.at(-1)?.[0]).toBe("/setup");
  });

  it.each([
    ["migration_connector_not_saved", "Your Nightscout connection is not saved yet."],
    [
      "migration_connector_no_url",
      "Your Nightscout connection has no URL. Enter it in the connection settings.",
    ],
    ["migration_url_invalid", "The Nightscout URL must start with http:// or https://."],
    ["migration_already_running", "An import is already running. Wait for it to finish."],
    [undefined, "Could not start the import. Try again."],
    ["not_a_known_code", "Could not start the import. Try again."],
  ])("words a refused start by its code (%s)", async (code, sentence) => {
    vi.mocked(startFromConnector).mockRejectedValueOnce({
      status: 400,
      body: {
        message: "Could not connect to mongodb://owner:hunter2@db.example/ns",
        ...(code ? { code } : {}),
      },
    });
    await renderAtPath();
    await migrationCard().click();
    await continueButton().click();

    await page.getByRole("button", { name: "Stub: complete" }).click();
    await skipButton().click();

    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    await expect.element(page.getByTestId("start-error")).toMatchTextContent(sentence);
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });
});

describe("setup units step", () => {
  const mgdlCard = () => page.getByRole("radio", { name: /^mg\/dL/ });
  const mmolCard = () => page.getByRole("radio", { name: /^mmol\/L/ });
  const browserZone = Intl.DateTimeFormat().resolvedOptions().timeZone;

  async function reachUnits() {
    await renderAtPath();
    await continueButton().click();
    await expect.element(unitsHeading()).toBeVisible();
  }

  async function reachUnitsFromNightscout() {
    await renderAtPath();
    await migrationCard().click();
    await continueButton().click();
    await page.getByRole("button", { name: "Stub: complete" }).click();
    await expect.element(unitsHeading()).toBeVisible();
  }

  it("comes before any data, with the suggested units and an example in each", async () => {
    await reachUnits();

    await expect.element(page.getByText("Step 3 of 6")).toBeVisible();
    await expect.element(mmolCard()).toHaveAttribute("aria-checked", "true");
    await expect.element(mgdlCard()).toHaveAttribute("aria-checked", "false");
    await expect.element(mmolCard()).toMatchTextContent(/6\.1\s*mmol\/L/);
    await expect.element(mmolCard()).toMatchTextContent(/3\.9–10\.0 mmol\/L/);
    await expect.element(mgdlCard()).toMatchTextContent(/110\s*mg\/dL/);
    await expect.element(mgdlCard()).toMatchTextContent(/70–180 mg\/dL/);
    expect(unitsAnswer.asked).toContainEqual({ locale: navigator.language, fromNightscout: false });
  });

  it.each([
    [{ relationship: "Self" }, /Pick the unit your meter/],
    [{ relationship: "Caregiver", patientName: "Sam" }, /Pick the unit Sam's meter/],
    [{}, /Pick the unit the meter/],
  ])("speaks of whoever it is for (%o)", async (answer, wording) => {
    relationship.stored = answer;
    await reachUnits();

    await expect.element(page.getByText(wording)).toBeVisible();
  });

  it("offers this device's timezone to confirm", async () => {
    await reachUnits();

    await expect.element(page.getByText(/Detected from this device/)).toBeVisible();
    await expect.element(page.getByRole("combobox")).toMatchTextContent(browserZone);
  });

  it("saves the chosen units and timezone and shows the app in them", async () => {
    await reachUnits();

    await mgdlCard().click();
    await continueButton().click();

    expect(unitsAnswer.set).toHaveBeenCalledWith({ glucoseUnits: "mg/dl", timezone: browserZone });
    expect(applyPreferences).toHaveBeenCalledWith(
      { glucoseUnits: "mg/dl" },
      { refreshCookie: true }
    );
    await expect.element(sendingCopy()).toBeVisible();
  });

  it("keeps a stored timezone over this device's", async () => {
    unitsAnswer.stored = { glucoseUnits: "mmol", timezone: "Pacific/Auckland" };
    await reachUnits();

    await continueButton().click();

    expect(unitsAnswer.set).toHaveBeenCalledWith({
      glucoseUnits: "mmol",
      timezone: "Pacific/Auckland",
    });
  });

  // The step shows a checked unit; leaving it any way but with that unit saved would put the
  // app in mg/dL whatever was shown.
  it("saves the units and timezone it shows when skipped", async () => {
    await reachUnits();

    await skipButton().click();

    expect(unitsAnswer.set).toHaveBeenCalledWith({ glucoseUnits: "mmol", timezone: browserZone });
    expect(applyPreferences).toHaveBeenCalledWith(
      { glucoseUnits: "mmol" },
      { refreshCookie: true }
    );
    await expect.element(sendingCopy()).toBeVisible();
  });

  it("stays on the step when a skip cannot save", async () => {
    unitsAnswer.set.mockRejectedValueOnce(new Error("boom"));
    await reachUnits();

    await skipButton().click();

    await expect.element(unitsHeading()).toBeVisible();
    await expect.element(page.getByRole("alert")).toBeVisible();
  });

  it("saves once however often Continue is pressed", async () => {
    let finishSave: () => void = () => {};
    unitsAnswer.set.mockImplementationOnce(
      () => new Promise<void>((resolve) => (finishSave = resolve))
    );
    await reachUnits();

    await continueButton().click();
    await expect.element(continueButton()).toBeDisabled();
    await expect.element(skipButton()).toBeDisabled();
    finishSave();

    await expect.element(sendingCopy()).toBeVisible();
    expect(unitsAnswer.set).toHaveBeenCalledOnce();
  });

  it("stays on the step when the answer cannot be saved", async () => {
    unitsAnswer.set.mockRejectedValueOnce(new Error("boom"));
    await reachUnits();

    await continueButton().click();

    await expect.element(unitsHeading()).toBeVisible();
    await expect.element(page.getByRole("alert")).toBeVisible();
    expect(applyPreferences).not.toHaveBeenCalled();
  });

  it("asks the connected Nightscout and says the answer came from it", async () => {
    unitsAnswer.stored = {
      glucoseUnits: "mmol",
      timezone: "Europe/Dublin",
      nightscout: { displayUnits: "mmol", profileUnits: "mmol", profileTimezone: "Europe/Dublin" },
    };
    await reachUnitsFromNightscout();

    expect(unitsAnswer.asked).toContainEqual({ locale: navigator.language, fromNightscout: true });
    await expect.element(page.getByText(/filled these in from your Nightscout/)).toBeVisible();
    await expect.element(page.getByTestId("profile-units-mismatch")).not.toBeInTheDocument();
  });

  it("says plainly when the Nightscout profile is in other units", async () => {
    unitsAnswer.stored = {
      glucoseUnits: "mg/dl",
      nightscout: { displayUnits: "mg/dl", profileUnits: "mmol" },
    };
    await reachUnitsFromNightscout();

    const mismatch = page.getByTestId("profile-units-mismatch");
    await expect.element(mismatch).toMatchTextContent(/Your Nightscout profile uses mmol\/L/);
    await expect.element(mismatch).toMatchTextContent(/you have chosen mg\/dL/);

    await mmolCard().click();

    await expect.element(mismatch).not.toBeInTheDocument();
  });

  it("says so when the Nightscout could not be read", async () => {
    unitsAnswer.stored = { glucoseUnits: "mg/dl", nightscoutUnavailable: true };
    await reachUnitsFromNightscout();

    await expect.element(page.getByText(/could not read your Nightscout's settings/)).toBeVisible();
  });

  it("starts the import when the step is skipped", async () => {
    vi.mocked(startFromConnector).mockClear();
    await reachUnitsFromNightscout();

    await skipButton().click();

    expect(startFromConnector).toHaveBeenCalledWith("nightscout");
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
  });

  it("does not restart an import still running after going back", async () => {
    vi.mocked(startFromConnector).mockClear();
    vi.mocked(startFromConnector).mockResolvedValueOnce({ id: "job-1" });
    await reachUnitsFromNightscout();

    await continueButton().click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    migrationHistory.jobs = [{ id: "job-1", state: MigrationJobState.Running }];
    await page.getByRole("button", { name: "Stub: settle" }).click();
    await page.getByRole("button", { name: "Back" }).click();
    await continueButton().click();

    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    expect(startFromConnector).toHaveBeenCalledOnce();
  });

  it("starts a new import after a failed one is reconnected", async () => {
    vi.mocked(startFromConnector).mockClear();
    vi.mocked(startFromConnector).mockResolvedValueOnce({ id: "job-failed" });
    await reachUnitsFromNightscout();

    await continueButton().click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    migrationHistory.jobs = [{ id: "job-failed", state: MigrationJobState.Failed }];
    await page.getByRole("button", { name: "Stub: settle" }).click();
    await page.getByRole("button", { name: "Back" }).click();
    await page.getByRole("button", { name: "Back" }).click();
    await page.getByRole("button", { name: "Stub: complete" }).click();
    await expect.element(unitsHeading()).toBeVisible();
    await continueButton().click();

    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    expect(startFromConnector).toHaveBeenCalledTimes(2);
  });

  it("starts the import and shows it when the sidebar jumps past it", async () => {
    vi.mocked(startFromConnector).mockClear();
    await reachUnitsFromNightscout();
    await continueButton().click();
    await page.getByRole("button", { name: "Stub: settle" }).click();
    await continueButton().click();
    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
    await page.getByRole("button", { name: "Units and timezone" }).click();
    await expect.element(unitsHeading()).toBeVisible();
    vi.mocked(startFromConnector).mockClear();

    await page.getByRole("button", { name: "Finish", exact: true }).click();

    expect(startFromConnector).toHaveBeenCalledWith("nightscout");
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
  });

  it("starts the import once the step is answered", async () => {
    vi.mocked(startFromConnector).mockClear();
    await reachUnitsFromNightscout();

    expect(startFromConnector).not.toHaveBeenCalled();
    await continueButton().click();

    expect(startFromConnector).toHaveBeenCalledWith("nightscout");
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
  });
});

describe("setup after a refused provider sign-in", () => {
  const tryAgain = "Sign-in failed. Try again.";

  function signedOut(search: string) {
    appPage.url = new URL(`http://localhost/setup${search}`);
    appPage.data = { setupRequired: true, tenantExists: true };
  }

  it.each([
    ["sign_in_failed", tryAgain],
    ["remote_account", tryAgain],
    ["factor_removed", tryAgain],
    ["Call this number", tryAgain],
    ["not_a_member", "This account is not a member."],
    ["setup_already_complete", tryAgain],
  ])(
    "says why on the account step, and never the text of the address (%s)",
    async (reason, says) => {
      signedOut(`?reason=${encodeURIComponent(reason)}`);
      await render(SetupPage);

      await expect.element(page.getByText("Step 2 of 2")).toBeVisible();
      await expect.element(page.getByRole("alert")).toMatchTextContent(says);
      await expect.element(page.getByText(reason, { exact: false })).not.toBeInTheDocument();
    }
  );

  it("says nothing on an ordinary visit", async () => {
    signedOut("");
    await render(SetupPage);

    await expect.element(page.getByText("Step 2 of 2")).toBeVisible();
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
  });

  it("drops the reason once the owner tries again", async () => {
    signedOut("?reason=sign_in_failed");
    await render(SetupPage);
    await expect.element(page.getByRole("alert")).toBeVisible();

    await page.getByRole("button", { name: "Stub: attempt" }).click();

    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
  });

  it.each([
    ["not_a_member", "This account is not a member."],
    ["setup_already_complete", "Setup is already complete. Sign in instead."],
    ["sign_in_failed", tryAgain],
  ])("offers the sign-in page once setup is closed (%s)", async (reason, says) => {
    appPage.url = new URL(`http://localhost/setup?reason=${reason}`);
    appPage.data = { setupRequired: false, tenantExists: true, closed: true };
    await render(SetupRoute);

    await expect.element(page.getByRole("alert")).toMatchTextContent(says);
    await expect
      .element(page.getByRole("link", { name: "Go to sign in" }))
      .toHaveAttribute("href", "/auth/login?returnUrl=%2Fsetup");
  });
});

describe("setup steps in the sidebar", () => {
  const sidebar = (name: string) => page.getByRole("button", { name, exact: true });

  it("goes back to a step reached and forward again, but not past it", async () => {
    await renderAtPath();
    await continueButton().click();
    await expect.element(unitsHeading()).toBeVisible();

    await sidebar("Who it is for").click();
    await expect.element(page.getByText("Step 1 of 6")).toBeVisible();
    await expect.element(sidebar("Connect a data source")).toBeDisabled();
    await expect.element(sidebar("Finish")).toBeDisabled();
    await sidebar("Units and timezone").click();

    await expect.element(unitsHeading()).toBeVisible();
  });

  it("has reached nothing past the choice when the path changes", async () => {
    await renderAtPath();
    await skipToDataSource();
    await expect.element(page.getByText("Step 4 of 6")).toBeVisible();

    await sidebar("Choose your path").click();
    await migrationCard().click();

    await expect.element(sidebar("Connect Nightscout")).toBeDisabled();
    await expect.element(sidebar("Units and timezone")).toBeDisabled();
    await expect.element(sidebar("Who it is for")).toBeEnabled();
  });

  it("keeps the account step while recovery codes show on it", async () => {
    appPage.data = { setupRequired: true, tenantExists: true };
    await render(SetupPage);
    const saved = registerCodesOnScreen();

    await sidebar("Name your instance").click();
    await expect.element(page.getByText("Step 2 of 2")).toBeVisible();

    saved();
    await sidebar("Name your instance").click();
    await expect.element(page.getByText("Step 1 of 2")).toBeVisible();
    await sidebar("Create your account").click();
    await expect.element(page.getByText("Step 2 of 2")).toBeVisible();
  });
});

describe("setup after a reload", () => {
  const KEY = "nocturne.setup.progress";
  const stored = () => JSON.parse(sessionStorage.getItem(KEY) ?? "null");

  /** Unmounts the wizard and mounts a new one over what the browser kept. */
  async function reload(view: { unmount: () => Promise<void> | void }) {
    await view.unmount();
    await render(SetupPage);
  }

  async function toDataSource() {
    const view = await render(SetupPage);
    await skipButton().click();
    await expect.element(freshCard()).toBeVisible();
    await skipToDataSource();
    await expect.element(sendingCopy()).toBeVisible();
    return view;
  }

  async function toMigrationUnits() {
    const view = await render(SetupPage);
    await skipButton().click();
    await migrationCard().click();
    await continueButton().click();
    await page.getByRole("button", { name: "Stub: complete" }).click();
    await expect.element(unitsHeading()).toBeVisible();
    return view;
  }

  it("keeps the step and what was reached", async () => {
    const view = await toDataSource();
    await page.getByRole("button", { name: "Units and timezone" }).click();
    await expect.element(unitsHeading()).toBeVisible();

    await reload(view);

    await expect.element(unitsHeading()).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Connect a data source", exact: true }))
      .toBeEnabled();
    await expect.element(page.getByRole("button", { name: "Finish" })).toBeDisabled();
  });

  it("keeps the chosen connector, and what the finish says of it", async () => {
    const view = await toDataSource();
    await page.getByRole("button", { name: "Stub: choose dexcom" }).click();
    await expect.element(page.getByTestId("connector-id")).toMatchTextContent("dexcom");

    await view.unmount();
    const second = await render(SetupPage);

    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    await expect.element(page.getByTestId("connector-id")).toMatchTextContent("dexcom");

    await page.getByRole("button", { name: "Stub: connector saved" }).click();
    await expect.element(page.getByText(/Your data source is saved/)).toBeVisible();
    await reload(second);

    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
    await expect.element(page.getByText(/Your data source is saved/)).toBeVisible();
  });

  it("asks for the source again when a phone app was being set up", async () => {
    const view = await toDataSource();
    await page.getByRole("button", { name: "Stub: choose xdrip" }).click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();

    await reload(view);

    await expect.element(sendingCopy()).toBeVisible();
  });

  it("keeps the connected Nightscout, so leaving the units step still starts the import", async () => {
    vi.mocked(startFromConnector).mockClear();
    const view = await toMigrationUnits();

    await reload(view);

    await expect.element(unitsHeading()).toBeVisible();
    await expect.element(page.getByText("Nightscout migration", { exact: true })).toBeVisible();
    expect(startFromConnector).not.toHaveBeenCalled();
    await continueButton().click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    expect(startFromConnector).toHaveBeenCalledWith("nightscout");
  });

  it("goes on watching a running import and starts none", async () => {
    vi.mocked(startFromConnector).mockClear().mockResolvedValueOnce({ id: "job-1" });
    const view = await toMigrationUnits();
    await continueButton().click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    migrationHistory.jobs = [{ id: "job-1", state: MigrationJobState.Running }];

    await reload(view);

    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    expect(startFromConnector).toHaveBeenCalledOnce();
  });

  it("still says how the import ended on the finish", async () => {
    vi.mocked(startFromConnector).mockClear().mockResolvedValueOnce({ id: "job-1" });
    const view = await toMigrationUnits();
    await continueButton().click();
    await page.getByRole("button", { name: "Stub: settle" }).click();
    await continueButton().click();
    await expect.element(page.getByText(/now has a copy of/)).toBeVisible();

    await reload(view);

    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
    await expect.element(page.getByText(/now has a copy of/)).toBeVisible();
  });

  it("does not start a failed import again by itself", async () => {
    vi.mocked(startFromConnector).mockClear().mockResolvedValueOnce({ id: "job-1" });
    const view = await toMigrationUnits();
    await continueButton().click();
    await expect.element(page.getByText("Step 5 of 6")).toBeVisible();
    migrationHistory.jobs = [{ id: "job-1", state: MigrationJobState.Failed }];

    await reload(view);

    await expect.element(unitsHeading()).toBeVisible();
    expect(startFromConnector).toHaveBeenCalledOnce();
  });

  it.each([
    ["a step of the other path", { path: "fresh", step: "import", furthest: "import" }],
    ["a path that does not exist", { path: "other", step: "units", furthest: "units" }],
    ["no step", { path: "fresh" }],
  ])("starts from the first step when the browser kept %s", async (_, kept) => {
    sessionStorage.setItem(
      KEY,
      JSON.stringify({ connector: null, source: null, importResult: null, ...kept })
    );
    await render(SetupPage);

    await expect.element(page.getByText("Step 1 of 6")).toBeVisible();
    await expect.poll(stored).toMatchObject({ path: null, step: "who", furthest: "who" });
  });

  it("forgets the progress once setup is recorded as finished, and only then", async () => {
    markSetupComplete.mockReset().mockResolvedValueOnce({ success: true, completed: false });
    await toDataSource();
    expect(stored()).toMatchObject({ path: "fresh", step: "cgm" });

    await page.getByRole("button", { name: "Exit setup" }).click();
    await expect.poll(() => markSetupComplete.mock.calls.length).toBe(1);
    expect(stored()).toMatchObject({ step: "cgm" });

    markSetupComplete.mockResolvedValueOnce({ success: true, completed: true });
    await page.getByRole("button", { name: "Exit setup" }).click();
    await expect.poll(stored).toBeNull();
  });

  it("starts a new account from the first step, whatever an earlier one left", async () => {
    await (await toDataSource()).unmount();
    appPage.data = { setupRequired: true, tenantExists: true };
    await render(SetupPage);

    expect(stored()).toMatchObject({ step: "cgm" });
    await page.getByRole("button", { name: "Stub: attempt" }).click();
    expect(stored()).toBeNull();
    await page.getByRole("button", { name: "Stub: account made" }).click();

    await expect.element(page.getByText("Step 1 of 6")).toBeVisible();
  });
});

describe("the plan of a setup guide link", () => {
  const ask = () => page.getByRole("button", { name: "Use this plan" });
  const line = () => page.getByRole("group", { name: "Your plan" });
  /** A link that the person opens in the tab while the setup runs. */
  const openLink = (...ids: PlanProductId[]) => {
    writePlan({ ids });
    guidePlan.restore();
  };

  beforeEach(() => {
    writePlan({ ids: ["nightscout", "dexcom"] });
    appPage.data = { effectivePermissions: ["*"] };
  });
  afterEach(() => writePlan(null));

  it("chooses the Nightscout path for the owner after the yes, and saves nothing", async () => {
    await render(SetupPage);
    await ask().click();
    await skipButton().click();

    await expect.element(migrationCard()).toBeChecked();
    expect(relationship.set).not.toHaveBeenCalled();
    expect(unitsAnswer.set).not.toHaveBeenCalled();
    expect(startFromConnector).not.toHaveBeenCalled();
  });

  it.each([true, false])("says at the end where the plan is, with a plan: %s", async (accepts) => {
    await render(SetupPage);
    if (accepts) await ask().click();
    else await page.getByRole("button", { name: "Do not use it" }).click();
    await skipButton().click();
    await freshCard().click();
    await skipToDataSource();
    await page.getByRole("button", { name: "Stub: choose dexcom" }).click();
    await page.getByRole("button", { name: "Stub: connector saved" }).click();

    await expect.element(page.getByText("Step 6 of 6")).toBeVisible();
    expect(page.getByText(/To see your plan here again/).elements()).toHaveLength(accepts ? 1 : 0);
  });

  it("chooses nothing before the yes", async () => {
    writePlan(null);
    await renderAtPath();
    openLink("nightscout");
    await expect.element(ask()).toBeVisible();
    await expect.element(freshCard()).not.toBeInTheDocument();

    await page.getByRole("button", { name: "Do not use it" }).click();
    await expect.element(freshCard()).toBeChecked();
  });

  it("leaves the path of a plan without Nightscout", async () => {
    writePlan({ ids: ["dexcom"] });
    await render(SetupPage);
    await ask().click();
    await skipButton().click();

    await expect.element(freshCard()).toBeChecked();
  });

  it("does not change a path that the person already took", async () => {
    writePlan(null);
    await renderAtPath();
    await skipToDataSource();
    await expect.element(sendingCopy()).toBeVisible();

    openLink("nightscout");
    await ask().click();

    await expect.element(line()).toMatchTextContent("From your plan Nightscout, in step 2.");
    await expect.element(sendingCopy()).toBeVisible();
    await expect.element(page.getByText("Step 4 of 6")).toBeVisible();
  });

  it("is asked of nobody but an owner", async () => {
    appPage.data = { effectivePermissions: ["glucose.read", "tenant.settings"] };
    await renderAtPath();

    expect(ask().elements()).toHaveLength(0);
  });

  it("waits for the account of the first owner", async () => {
    appPage.data = { setupRequired: true, tenantExists: true };
    await render(SetupPage);
    expect(ask().elements()).toHaveLength(0);
    await page.getByRole("button", { name: "Stub: account made" }).click();

    await ask().click();
    await skipButton().click();

    await expect.element(migrationCard()).toBeChecked();
  });

  it("gives the path back when it is removed before the path step is done", async () => {
    await render(SetupPage);
    await ask().click();
    await skipButton().click();
    await expect.element(migrationCard()).toBeChecked();

    await page.getByRole("button", { name: "Remove the plan" }).click();

    await expect.element(freshCard()).toBeChecked();
    await skipToDataSource();
    await expect.element(sendingCopy()).toBeVisible();
  });

  it("keeps the path that the person went on with when it is removed", async () => {
    await render(SetupPage);
    await ask().click();
    await skipButton().click();
    await continueButton().click();
    await expect.element(page.getByText("Step 3 of 6")).toBeVisible();

    await page.getByRole("button", { name: "Remove the plan" }).click();

    await expect.element(page.getByText("Nightscout migration")).toBeVisible();
  });

  it("does not win from the path that the person selected, also after a reload", async () => {
    appPage.data = {
      effectivePermissions: ["*"],
      tenantSlug: "dev",
      user: { subjectId: "subject-1" },
    };
    writePlan(null);
    const first = await render(SetupPage);
    await skipButton().click();
    await migrationCard().click();
    await freshCard().click();
    openLink("nightscout", "dexcom");
    await ask().click();
    await expect.element(page.getByTestId("plan-in-use")).toBeVisible();
    await expect.element(freshCard()).toBeChecked();
    await first.unmount();

    await render(SetupPage);
    await expect.element(page.getByTestId("plan-in-use")).toBeVisible();
    await expect.element(freshCard()).toBeChecked();
  });

  it("shows the Nightscout path first and marks it, and names the step of the next mark", async () => {
    await render(SetupPage);
    await ask().click();
    await expect.element(line()).toMatchTextContent("From your plan Nightscout, in step 2.");
    await skipButton().click();

    await expect.element(line()).toMatchTextContent("From your plan Nightscout, in this step.");
    const cards = page.getByRole("radio").elements();
    expect(cards[0]).toBe(migrationCard().element());
    await expect.element(migrationCard()).toMatchTextContent(/From your plan/);
    await expect.element(freshCard()).not.toMatchTextContent(/From your plan/);
  });

  it("names a second source after the first one is connected, and sends an app to the guide after Nightscout", async () => {
    writePlan({ ids: ["dexcom", "glooko"] });
    const first = await render(SetupPage);
    await ask().click();
    await expect.element(line()).toMatchTextContent("Dexcom and Glooko, in step 4.");
    await skipButton().click();
    await skipToDataSource();
    await page.getByRole("button", { name: "Stub: choose dexcom" }).click();
    await expect.element(line()).toMatchTextContent("From your plan Dexcom, in this step.");
    // One in the line above the steps, and one where the person signs in.
    expect(page.getByText("From your plan").elements()).toHaveLength(2);
    await page.getByRole("button", { name: "Stub: connector saved" }).click();
    await expect
      .element(line())
      .toMatchTextContent("From your plan Glooko, in the setup list after these steps.");

    // Another source on the screen is not a saved one, and the saved one stays saved.
    await page.getByRole("button", { name: /Connect a data source/ }).click();
    await expect.element(line()).toMatchTextContent("From your plan Glooko, in this step.");
    await page.getByRole("button", { name: "Stub: choose glooko" }).click();
    await expect.element(line()).toMatchTextContent("From your plan Glooko, in this step.");
    await first.unmount();

    sessionStorage.clear();
    writePlan({ ids: ["nightscout", "loop"] });
    await render(SetupPage);
    await ask().click();
    await skipButton().click();
    await continueButton().click();
    await expect.element(line()).toMatchTextContent("From your plan Nightscout, in this step.");
    await page.getByRole("button", { name: /^Stub: complete/i }).click();
    await expect
      .element(line())
      .toMatchTextContent(
        "Move Loop with the guide. The people who look at Nightscout move first."
      );
  });

  it("marks an app in the source step, and not an account that it covers", async () => {
    writePlan({ ids: ["dexcom", "loop"] });
    await render(SetupPage);
    await ask().click();
    await expect.element(line()).toMatchTextContent("From your plan Loop, in step 4.");
    await skipButton().click();
    await skipToDataSource();
    await expect.element(page.getByTestId("stub-planned")).toMatchTextContent(/^loop$/);
  });

  it("sends an app to the guide when the person selects the Nightscout path", async () => {
    writePlan({ ids: ["loop"] });
    await render(SetupPage);
    await ask().click();
    await skipButton().click();
    await expect.element(line()).toMatchTextContent("From your plan Loop, in step 4.");
    await migrationCard().click();
    await expect.element(line()).toMatchTextContent(/^Move Loop with the guide\./);
  });

  describe("over a reload", () => {
    const signedIn = {
      effectivePermissions: ["*"],
      tenantSlug: null,
      user: { subjectId: "subject-1" },
    };

    it("leaves no path behind when another link takes its place", async () => {
      appPage.data = signedIn;
      const first = await render(SetupPage);
      await ask().click();
      await skipButton().click();
      await expect.element(migrationCard()).toBeChecked();
      await first.unmount();

      writePlan({ ids: ["dexcom"] });
      await render(SetupPage);

      await ask().click();
      await expect.element(freshCard()).toBeChecked();
    });

    it("leaves the person the path that they selected and the plan gives too", async () => {
      appPage.data = signedIn;
      writePlan(null);
      const first = await render(SetupPage);
      await skipButton().click();
      await migrationCard().click();
      openLink("nightscout");
      await ask().click();
      await first.unmount();

      await render(SetupPage);
      await page.getByRole("button", { name: "Remove the plan" }).click();

      await expect.element(migrationCard()).toBeChecked();
    });
  });
});
