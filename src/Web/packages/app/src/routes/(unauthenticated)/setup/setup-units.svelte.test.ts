import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { openRequests, router, type OpenRequest } from "#lib/test-stubs/kit-client.js";

// The units are asked for by Kit's own query code, which keeps an answer that a page read before.
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
const setUnitsAndTimezone = vi.hoisted(() => vi.fn(async () => {}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", async () => ({
  ...(await (
    await import("#lib/test-stubs/kit-remote.js")
  ).remoteModule({ queries: ["getUnitsAndTimezone"] })),
  getPatientRelationship: () => remoteQuery(() => ({})),
  setPatientRelationship: vi.fn(),
  setUnitsAndTimezone,
}));
vi.mock("./setup.remote", () => ({ markSetupComplete: vi.fn() }));
vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({ completeOnboarding: vi.fn() }));
vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getEngineHost: () => ({ ready: true, booting: null }),
}));
vi.mock("#lib/api/generated/migrations.generated.remote.js", () => ({
  getHistory: () => remoteQuery(() => []),
  startFromConnector: vi.fn(async () => ({ id: "job" })),
}));
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getServicesOverview: () => remoteQuery(() => null),
  getActiveDataSources: () => remoteQuery(() => []),
  getUploaderSetup: () => remoteQuery(() => null),
}));
vi.mock("#lib/api/generated/configurations.generated.remote.js", () => ({
  getAllConnectorStatus: () => remoteQuery(() => []),
}));
vi.mock("./steps/NightscoutConnect.svelte", async () => ({
  default: (await import("#lib/test-stubs/Complete.test-stub.svelte")).default,
}));
vi.mock("./steps/ImportProgress.svelte", async () => ({
  default: (await import("#lib/test-stubs/ImportProgress.test-stub.svelte")).default,
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetupComplete.test-stub.svelte")).default,
}));

import { page as appPage } from "$app/state";
import SetupWizard from "./SetupWizard.svelte";

const SITE_A = {
  glucoseUnits: "mmol",
  timezone: "Europe/Oslo",
  nightscout: { displayUnits: "mmol", profileTimezone: "Europe/Oslo" },
};
const SITE_B = {
  glucoseUnits: "mg/dl",
  timezone: "America/Denver",
  nightscout: { displayUnits: "mg/dl", profileTimezone: "America/Denver" },
};
const SITE_C = {
  glucoseUnits: "mmol",
  timezone: "Australia/Perth",
  nightscout: { displayUnits: "mmol", profileTimezone: "Australia/Perth" },
};

let requests: OpenRequest[];
const button = (name: string) => page.getByRole("button", { name, exact: true });
const mmol = () => page.getByRole("radio", { name: /mmol\/L/ });
const mgdl = () => page.getByRole("radio", { name: /mg\/dL/ });
const timezone = () => page.getByRole("combobox");
const asked = (count: number) => vi.waitFor(() => expect(requests).toHaveLength(count));

beforeEach(async () => {
  await page.viewport(1280, 900);
  sessionStorage.clear();
  appPage.data = {};
  router.query_map.clear();
  setUnitsAndTimezone.mockClear();
  requests = openRequests();
});
afterEach(() => vi.restoreAllMocks());

/** Connects site A and opens the units step, which asks for its settings. */
async function openUnits() {
  await render(SetupWizard);
  await button("Skip for now").click();
  await page.getByRole("radio", { name: /Migrate .*Nightscout data/ }).click();
  await button("Continue").click();
  await button("Stub: complete").click();
  await asked(1);
}

/** Connects site A, and shows its answer on the units step. */
async function connectSiteA() {
  await openUnits();
  requests[0].answer(SITE_A);
  await expect.element(mmol()).toBeChecked();
  await expect.element(timezone()).toMatchTextContent(/Oslo/);
}

it("shows and saves the units and time zone of the Nightscout that replaced another", async () => {
  await connectSiteA();
  await button("Back").click();
  await button("Stub: complete").click();

  await asked(2);
  await expect.element(mmol()).not.toBeChecked();
  await expect.element(button("Continue")).toBeDisabled();
  requests[1].answer(SITE_B);

  await expect.element(mgdl()).toBeChecked();
  await expect.element(timezone()).toMatchTextContent(/Denver/);
  await button("Skip for now").click();
  await vi.waitFor(() =>
    expect(setUnitsAndTimezone).toHaveBeenCalledExactlyOnceWith({
      glucoseUnits: "mg/dl",
      timezone: "America/Denver",
    })
  );
});

it("asks again when the address was saved but the step did not finish", async () => {
  await connectSiteA();
  await button("Back").click();
  await page.getByRole("button", { name: /Units and timezone/ }).click();

  await asked(2);
  await expect.element(mmol()).not.toBeChecked();
  requests[1].answer(SITE_B);
  await expect.element(mgdl()).toBeChecked();
});

it("does not go back to the old answer when the new site cannot be read", async () => {
  await connectSiteA();
  await button("Back").click();
  await button("Stub: complete").click();
  await asked(2);

  requests[1].fail();
  await new Promise((resolve) => setTimeout(resolve, 100));

  await expect.element(mmol()).not.toBeChecked();
  await expect.element(button("Continue")).toBeDisabled();
});

it("does not take the late answer of an earlier address for the new one", async () => {
  await connectSiteA();
  await button("Back").click();
  await button("Stub: complete").click();
  await asked(2);
  await button("Back").click();
  await button("Stub: complete").click();
  await expect.element(button("Continue")).toBeDisabled();
  // Kit would let this answer replace a newer one, so the next request waits for it.
  expect(requests).toHaveLength(2);

  requests[1].answer(SITE_A);
  await asked(3);
  await expect.element(mmol()).not.toBeChecked();
  requests[2].answer(SITE_B);

  await expect.element(mgdl()).toBeChecked();
  await expect.element(timezone()).toMatchTextContent(/Denver/);
});

const pickTimezone = async (zone: string) => {
  await timezone().click();
  await page.getByPlaceholder("Search timezones...").last().fill(zone);
  await page.getByRole("option", { name: zone }).click();
};

it("does not save this device's time zone before the site has answered", async () => {
  await connectSiteA();
  await button("Back").click();
  await button("Stub: complete").click();
  await asked(2);

  await mgdl().click();
  await expect.element(mgdl()).toBeChecked();
  await expect.element(page.getByText(/We are reading your settings/)).toBeVisible();
  await expect.element(button("Continue")).toBeDisabled();
  await expect.element(button("Skip for now")).toBeDisabled();

  requests[1].answer(SITE_B);
  await expect.element(timezone()).toMatchTextContent(/Denver/);
  await expect.element(button("Continue")).toBeEnabled();
});

it("asks for the time zone when the settings cannot be read", async () => {
  await connectSiteA();
  await button("Back").click();
  await button("Stub: complete").click();
  await asked(2);
  requests[1].fail();

  await expect.element(page.getByText(/We could not read your settings/)).toBeVisible();
  await mmol().click();
  await expect.element(button("Continue")).toBeDisabled();
  await pickTimezone("Europe/Paris");
  await button("Continue").click();

  await vi.waitFor(() =>
    expect(setUnitsAndTimezone).toHaveBeenCalledExactlyOnceWith({
      glucoseUnits: "mmol",
      timezone: "Europe/Paris",
    })
  );
});

it.each([
  ["drops a choice made for the Nightscout that was replaced", SITE_C, mmol, /Perth/],
  ["keeps a choice while Nightscout says the same", SITE_A, mgdl, /Paris/],
])("%s", async (_, second, unit, zone) => {
  await connectSiteA();
  await mgdl().click();
  await pickTimezone("Europe/Paris");
  await button("Back").click();
  await button("Stub: complete").click();
  await asked(2);
  await expect.element(mgdl()).not.toBeChecked();
  await expect.element(button("Continue")).toBeDisabled();

  requests[1].answer(second);
  await expect.element(unit()).toBeChecked();
  await expect.element(timezone()).toMatchTextContent(zone);
});

it("keeps a choice made before the first answer", async () => {
  await openUnits();
  await mgdl().click();
  await pickTimezone("Europe/Paris");
  await button("Back").click();
  await button("Stub: complete").click();

  requests[0].answer(SITE_A);
  await asked(2);
  requests[1].answer(SITE_A);

  await expect.element(mgdl()).toBeChecked();
  await expect.element(timezone()).toMatchTextContent(/Paris/);
});
