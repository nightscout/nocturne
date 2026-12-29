import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createQueryResource, remoteQuery } from "#lib/test-stubs/remote-resource.js";

/** What the server knows of the site. It is the one thing that two browsers share. */
const site = vi.hoisted(() => ({
  completed: false,
  runs: [] as { id: string; state: MigrationJobState }[],
  recentDataReady: false,
  hasFailures: false,
  connected: [] as string[],
  timezone: undefined as string | undefined,
  refusesCompletion: false,
}));
const calls = vi.hoisted(() => ({ complete: vi.fn(), start: vi.fn() }));

vi.mock("./setup.remote", () => ({
  markSetupComplete: async () => {
    calls.complete();
    site.completed ||= !site.refusesCompletion;
    return { success: true, completed: site.completed };
  },
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: vi.fn(async () => {}),
}));
vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getEngineHost: () => ({ ready: true, booting: null }),
}));
vi.mock("#lib/api/generated/migrations.generated.remote.js", () => ({
  getHistory: () => createQueryResource(async () => [...site.runs]),
  getStatus: (id: string) =>
    createQueryResource(async () => ({
      ...site.runs.find((run) => run.id === id),
      progressPercentage: 40,
      collectionProgress: {},
      recentDataReady: site.recentDataReady,
      hasFailures: site.hasFailures,
    })),
  startFromConnector: async (connector: string) => {
    calls.start(connector);
    const run = { id: `job-${site.runs.length + 1}`, state: MigrationJobState.Running };
    site.runs = [run, ...site.runs];
    return run;
  },
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => ({})),
  setPatientRelationship: vi.fn(),
  getUnitsAndTimezone: () =>
    remoteQuery(() => ({ glucoseUnits: "mmol", timezone: site.timezone ?? "Europe/Oslo" })),
  setUnitsAndTimezone: async ({ timezone }: { timezone: string }) => {
    site.timezone = timezone;
  },
}));
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getServicesOverview: () => remoteQuery(() => null),
  getActiveDataSources: () => remoteQuery(() => []),
  getUploaderSetup: () => remoteQuery(() => null),
}));
vi.mock("./steps/NightscoutConnect.svelte", async () => ({
  default: (await import("#lib/test-stubs/Complete.test-stub.svelte")).default,
}));
vi.mock("#lib/components/connectors/DataSourceSelectionView.svelte", async () => ({
  default: (await import("#lib/test-stubs/DataSourceSelection.test-stub.svelte")).default,
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetupComplete.test-stub.svelte")).default,
}));
vi.mock("./hub/SetupHub.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import { goto } from "$app/navigation";
import { page as appPage } from "$app/state";
import { MigrationJobState } from "#lib/api/index.js";
import SetupRoute from "./+page@.svelte";
import { resumePoint } from "./setup-resume";

const step = (n: number) => page.getByText(`Step ${n} of 6`);
const anyStep = () => page.getByText(/Step \d of 6/);
const button = (name: string) => page.getByRole("button", { name, exact: true });
const done = () => page.getByTestId("already-done");

type Kept = [string, string][];

const kept = (): Kept => Object.entries(sessionStorage);

/** Opens /setup as the server answers it now, in a browser that kept `session`. */
async function open(session: Kept = []) {
  sessionStorage.clear();
  localStorage.clear();
  for (const [key, value] of session) sessionStorage.setItem(key, value);
  appPage.data = {
    hub: site.completed,
    resume: site.completed
      ? null
      : resumePoint({
          history: site.runs,
          connectors: site.connected.map((id) => ({ id, isConfigured: true })),
          timezone: site.timezone,
          outcome: { state: site.runs[0]?.state, hasFailures: site.hasFailures },
        }),
  };
  return render(SetupRoute);
}

async function toPath() {
  await button("Skip for now").click();
  await expect.element(step(2)).toBeVisible();
}

/** The Nightscout path up to the units step, whose Continue starts the import. */
async function connectNightscout() {
  await toPath();
  await page.getByRole("radio", { name: /Migrate .*Nightscout data/ }).click();
  await button("Continue").click();
  site.connected = ["nightscout"];
  await button("Stub: complete").click();
  await expect.element(step(4)).toBeVisible();
}

async function connectDexcom() {
  await toPath();
  await button("Continue").click();
  await button("Continue").click();
  await button("Stub: choose dexcom").click();
  site.connected = ["dexcom"];
  await button("Stub: connector saved").click();
}

beforeEach(async () => {
  await page.viewport(1280, 900);
  appPage.url = new URL("http://localhost/setup");
  Object.assign(site, {
    completed: false,
    runs: [],
    recentDataReady: false,
    hasFailures: false,
    connected: [],
    timezone: undefined,
    refusesCompletion: false,
  });
  calls.complete.mockClear();
  calls.start.mockClear();
  vi.mocked(goto).mockClear();
});

describe("setup closed at the end", () => {
  it("is complete without another tap, so the next visit gets the setup list", async () => {
    const view = await open();
    await connectDexcom();
    await expect.element(page.getByRole("heading", { name: "You are in." })).toBeVisible();
    await expect.poll(() => site.completed).toBe(true);
    await view.unmount();

    await open();

    await expect.element(anyStep()).not.toBeInTheDocument();
    expect(calls.complete).toHaveBeenCalledOnce();
  });

  it("stays on the end over a reload, and Continue does not record it again", async () => {
    const view = await open();
    await connectDexcom();
    await expect.poll(() => site.completed).toBe(true);
    await expect.poll(() => kept().join()).toContain('"recorded":true');
    const session = kept();
    await view.unmount();

    await open(session);
    await expect.element(step(6)).toBeVisible();
    await expect.element(page.getByText(/Your data source is saved/)).toBeVisible();
    await button("Continue").click();

    await expect.element(anyStep()).not.toBeInTheDocument();
    expect(vi.mocked(goto).mock.calls.at(-1)?.[0]).toBe("/setup");
    expect(calls.complete).toHaveBeenCalledOnce();
    expect(kept()).toEqual([]);
  });

  it("goes on at the end with the connected source when the server did not record it", async () => {
    site.refusesCompletion = true;
    const view = await open();
    await connectDexcom();
    await expect.element(page.getByTestId("finish-failed")).toBeVisible();
    await view.unmount();
    site.refusesCompletion = false;

    await open();

    await expect.element(step(6)).toBeVisible();
    await expect.element(page.getByText(/Your data source is saved/)).toBeVisible();
    await expect.poll(() => site.completed).toBe(true);
  });
});

describe("setup closed during the import", () => {
  it("opens at the running import, says so, and starts no second one", async () => {
    const view = await open();
    await connectNightscout();
    await button("Continue").click();
    await expect.element(step(5)).toBeVisible();
    await view.unmount();

    await open();

    await expect.element(step(5)).toBeVisible();
    await expect.element(done()).toMatchTextContent("The import from Nightscout is still running.");
    await expect.element(page.getByText("40%")).toBeVisible();
    expect(calls.start).toHaveBeenCalledOnce();
    expect(localStorage.getItem("nocturne.import.watched-job")).toContain("job-1");
  });

  it("still says over a reload that the import is running", async () => {
    const view = await open();
    await connectNightscout();
    await button("Continue").click();
    await expect.element(step(5)).toBeVisible();
    const session = kept();
    await view.unmount();

    await open(session);

    await expect.element(step(5)).toBeVisible();
    await expect.element(done()).toMatchTextContent("The import from Nightscout is still running.");
  });

  it("is complete as soon as the recent data is there", async () => {
    site.connected = ["nightscout"];
    site.runs = [{ id: "job-1", state: MigrationJobState.Running }];
    site.recentDataReady = true;

    await open();

    await expect.poll(() => site.completed).toBe(true);
    await expect.poll(() => vi.mocked(goto).mock.calls.at(-1)?.[0]).toBe("/");
  });

  it.each([
    [false, /now has a copy of/],
    [true, /Some of the Nightscout history was copied/],
  ])("opens at the end when the import finished meanwhile (faults: %s)", async (faults, says) => {
    site.connected = ["nightscout"];
    site.runs = [{ id: "job-1", state: MigrationJobState.Completed }];
    site.hasFailures = faults;

    await open();

    await expect.element(step(6)).toBeVisible();
    await expect.element(page.getByText(says)).toBeVisible();
    await expect.poll(() => site.completed).toBe(true);
    expect(calls.start).not.toHaveBeenCalled();
  });

  it("offers a failed import again, and starts one only when asked", async () => {
    site.connected = ["nightscout"];
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];

    await open();

    await expect.element(step(5)).toBeVisible();
    await expect.element(page.getByText(/The import failed/)).toBeVisible();
    expect(calls.start).not.toHaveBeenCalled();
    await button("Try again").click();
    await expect.poll(() => calls.start.mock.calls.length).toBe(1);
  });
});

describe("setup closed before the import", () => {
  it("does not ask for the connected Nightscout again", async () => {
    const view = await open();
    await connectNightscout();
    await view.unmount();

    await open();

    await expect.element(step(4)).toBeVisible();
    await expect.element(done()).toMatchTextContent(/Nightscout is already connected/);
    expect(calls.start).not.toHaveBeenCalled();
    await button("Continue").click();
    await expect.element(step(5)).toBeVisible();
    await expect.element(done()).not.toBeInTheDocument();
    expect(calls.start).toHaveBeenCalledExactlyOnceWith("nightscout");
  });

  it("starts at the first question with no source and no import", async () => {
    const view = await open();
    await toPath();
    await view.unmount();

    await open();

    await expect.element(step(1)).toBeVisible();
    await expect.element(done()).not.toBeInTheDocument();
  });
});

describe("setup in two browsers", () => {
  it("goes on in the second one, and the first one follows after a reload", async () => {
    const laptop = await open();
    await connectNightscout();
    const laptopKept = kept();
    await laptop.unmount();

    const phone = await open();
    await expect.element(step(4)).toBeVisible();
    await button("Continue").click();
    await expect.element(step(5)).toBeVisible();
    await phone.unmount();

    const laptopAgain = await open(laptopKept);
    await expect.element(step(5)).toBeVisible();
    await expect.element(done()).toMatchTextContent(/still running/);
    await laptopAgain.unmount();

    site.recentDataReady = true;
    const phoneAgain = await open();
    await expect.poll(() => site.completed).toBe(true);
    await phoneAgain.unmount();

    await open(laptopKept);
    await expect.element(anyStep()).not.toBeInTheDocument();
    expect(calls.start).toHaveBeenCalledOnce();
  });

  it("starts no second import from a page that was open all the time", async () => {
    await open();
    await connectNightscout();
    // The phone starts the import, and it finishes, while this page waits on the units.
    site.runs = [{ id: "job-1", state: MigrationJobState.Completed }];

    await button("Continue").click();

    await expect.element(step(5)).toBeVisible();
    await expect.element(page.getByText("100%")).toBeVisible();
    expect(calls.start).not.toHaveBeenCalled();
  });

  it("keeps the step that a person went back to over a reload", async () => {
    const view = await open();
    await connectNightscout();
    await button("Back").click();
    await expect.element(step(3)).toBeVisible();
    const session = kept();
    await view.unmount();

    await open(session);

    await expect.element(step(3)).toBeVisible();
    await expect.element(done()).not.toBeInTheDocument();
  });
});
