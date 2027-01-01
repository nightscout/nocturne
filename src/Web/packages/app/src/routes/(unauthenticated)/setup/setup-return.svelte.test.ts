import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createQueryResource, remoteQuery } from "#lib/test-stubs/remote-resource.js";

/** What the server knows of the site. It is the one thing that two browsers share. */
const site = vi.hoisted(() => ({
  completed: false,
  runs: [] as {
    id: string;
    state: MigrationJobState;
    from?: string;
    documentsMigrated?: number;
  }[],
  /** The Nightscout address that is saved now. */
  address: "a.example",
  recentDataReady: false,
  hasFailures: false,
  failureCause: undefined as MigrationFailureCause | undefined,
  /** The next import fails at the count, with `failureCause`. */
  startsFail: false,
  /** The saved connectors, and whether their sign-in was saved too. */
  connectors: {} as Record<string, boolean>,
  appSends: false,
  historyUnreadable: false,
  connectorsUnreadable: false,
  timezone: undefined as string | undefined,
  refusesCompletion: false,
}));
/** The runs, as the server compares each with the saved address. */
const history = () =>
  site.runs.map(({ from, ...run }) => ({
    ...run,
    hasFailures: site.hasFailures,
    isFromSavedNightscout: from && site.connectors.nightscout ? from === site.address : undefined,
  }));
const connectorStatus = () =>
  Object.entries(site.connectors).map(([connectorName, hasSecrets]) => ({
    connectorName,
    hasSecrets,
    hasDatabaseConfig: true,
    isEnabled: true,
  }));
const dataSources = () => (site.appSends ? [{ sourceType: "xdrip", entriesLast24h: 12 }] : []);
const calls = vi.hoisted(() => ({ record: vi.fn(), leave: vi.fn(), start: vi.fn() }));

vi.mock("./setup.remote", () => ({
  markSetupComplete: async () => {
    calls.leave();
    site.completed ||= !site.refusesCompletion;
    return { success: true, completed: site.completed };
  },
}));
vi.mock("#lib/api/generated/passkeys.generated.remote.js", () => ({
  completeOnboarding: async () => {
    calls.record();
    if (site.refusesCompletion) throw new Error("refused");
    site.completed = true;
    return { success: true };
  },
}));
vi.mock("$app/state", () => import("#lib/test-stubs/alert-editor-route.svelte.js"));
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
  getHistory: () => createQueryResource(async () => history()),
  getStatus: (id: string) =>
    createQueryResource(async () => ({
      ...site.runs.find((run) => run.id === id),
      progressPercentage: 40,
      failureCause: site.failureCause,
      collectionProgress: Object.fromEntries(
        site.runs
          .filter((run) => run.id === id && run.documentsMigrated !== undefined)
          .map(({ documentsMigrated }) => ["entries", { documentsMigrated }])
      ),
      recentDataReady: site.recentDataReady,
      hasFailures: site.hasFailures,
    })),
  startFromConnector: async (connector: string) => {
    calls.start(connector);
    if (site.runs.some((run) => run.state === MigrationJobState.Running))
      throw new Error("already running");
    const run = {
      id: `job-${site.runs.length + 1}`,
      from: site.address,
      state: site.startsFail ? MigrationJobState.Failed : MigrationJobState.Running,
    };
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
  getActiveDataSources: () => remoteQuery(() => dataSources()),
  getUploaderSetup: () => remoteQuery(() => null),
}));
vi.mock("#lib/api/generated/configurations.generated.remote.js", () => ({
  getAllConnectorStatus: () =>
    createQueryResource(async () => {
      if (site.connectorsUnreadable) throw new Error("down");
      return connectorStatus();
    }),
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
import { MigrationFailureCause, MigrationJobState } from "#lib/api/index.js";
import SetupRoute from "./+page@.svelte";
import { resumePoint } from "./setup-resume";

const step = (n: number) => page.getByText(`Step ${n} of 6`);
const anyStep = () => page.getByText(/Step \d of 6/);
const button = (name: string) => page.getByRole("button", { name, exact: true });
const done = () => page.getByTestId("already-done");
const copying = () => page.getByTestId("copying");

type Kept = [string, string][];

const kept = (): Kept => Object.entries(sessionStorage);

/**
 * Opens /setup as the server answers it now: a reload of a tab that kept `session`, or a visit with
 * nothing kept.
 */
async function open(session: Kept = [], load = session.length > 0 ? "reload" : "navigate") {
  vi.spyOn(performance, "getEntriesByType").mockReturnValue([
    { type: load } as PerformanceNavigationTiming,
  ]);
  sessionStorage.clear();
  localStorage.clear();
  for (const [key, value] of session) sessionStorage.setItem(key, value);
  appPage.data = {
    hub: site.completed,
    resume: site.completed
      ? null
      : resumePoint({
          history: site.historyUnreadable ? undefined : history(),
          connectors: connectorStatus(),
          dataSources: dataSources(),
          timezone: site.timezone,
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
  site.connectors = { nightscout: true };
  await button("Stub: complete").click();
  await expect.element(step(4)).toBeVisible();
}

async function chooseDexcom() {
  await toPath();
  await button("Continue").click();
  await button("Continue").click();
  await button("Stub: choose dexcom").click();
  await expect.element(step(5)).toBeVisible();
}

async function connectDexcom() {
  await chooseDexcom();
  site.connectors = { dexcom: true };
  await button("Stub: connector saved").click();
}

beforeEach(async () => {
  await page.viewport(1280, 900);
  Object.assign(site, {
    completed: false,
    runs: [],
    address: "a.example",
    recentDataReady: false,
    hasFailures: false,
    failureCause: undefined,
    startsFail: false,
    connectors: {},
    appSends: false,
    historyUnreadable: false,
    connectorsUnreadable: false,
    timezone: undefined,
    refusesCompletion: false,
  });
  calls.record.mockClear();
  calls.leave.mockClear();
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
    expect(calls.record).toHaveBeenCalledOnce();
    expect(calls.leave).not.toHaveBeenCalled();
  });

  it("stays on the end over a reload, until the person goes on", async () => {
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
    expect(calls.record).toHaveBeenCalledOnce();
    expect(kept()).toEqual([]);
  });

  it("gives the setup list to a later visit in the same tab, not the end again", async () => {
    const view = await open();
    await connectDexcom();
    await expect.poll(() => kept().join()).toContain('"recorded":true');
    const session = kept();
    await view.unmount();

    await open(session, "navigate");

    await expect.element(anyStep()).not.toBeInTheDocument();
  });

  it("goes on to the setup list when only the last try was recorded", async () => {
    site.refusesCompletion = true;
    await open();
    await connectDexcom();
    await expect.element(page.getByTestId("finish-failed")).toBeVisible();
    site.refusesCompletion = false;
    vi.mocked(goto).mockImplementationOnce(async () => {
      appPage.data = { hub: true };
    });

    await button("Continue").click();

    await expect.element(anyStep()).not.toBeInTheDocument();
    expect(vi.mocked(goto).mock.calls.at(-1)?.[0]).toBe("/setup");
    expect(kept()).toEqual([]);
  });

  it("asks the server again when a tab says it is recorded and the server does not", async () => {
    const view = await open();
    await connectDexcom();
    await expect.poll(() => kept().join()).toContain('"recorded":true');
    const session = kept();
    await view.unmount();
    site.completed = false;

    await open(session);

    await expect.poll(() => site.completed).toBe(true);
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
    await expect.element(copying()).toMatchTextContent(/still running/);
    await expect.element(done()).not.toBeInTheDocument();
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
    await expect.element(copying()).toMatchTextContent(/still running/);
    await expect.element(done()).not.toBeInTheDocument();
  });

  it("is complete as soon as the recent data is there", async () => {
    site.connectors = { nightscout: true };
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
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Completed }];
    site.hasFailures = faults;

    await open();

    await expect.element(step(6)).toBeVisible();
    await expect.element(page.getByText(says)).toBeVisible();
    await expect.poll(() => site.completed).toBe(true);
    expect(calls.start).not.toHaveBeenCalled();
  });

  it("offers a failed import again, and starts one only when asked", async () => {
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];

    await open();

    await expect.element(step(5)).toBeVisible();
    await expect
      .element(page.getByText("The import stopped before it finished. Select Try again."))
      .toBeVisible();
    await expect.element(copying()).not.toBeInTheDocument();
    expect(calls.start).not.toHaveBeenCalled();
    await button("Try again").click();
    await expect.poll(() => calls.start.mock.calls.length).toBe(1);
    await expect.element(copying()).toMatchTextContent(/^Nocturne is copying/);
  });

  it("still says over a reload why the import stopped, and starts none", async () => {
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];
    site.failureCause = MigrationFailureCause.ApiSecretRejected;
    const view = await open();
    await expect.element(page.getByText(/Check the API secret/)).toBeVisible();
    const session = kept();
    await view.unmount();

    await open(session);

    await expect.element(step(5)).toBeVisible();
    await expect.element(page.getByText(/Check the API secret/)).toBeVisible();
    await expect.element(copying()).not.toBeInTheDocument();
    await expect.element(button("Try again")).toBeVisible();
    expect(calls.start).not.toHaveBeenCalled();
  });

  it("puts the focus on the title when Try again fails once more", async () => {
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];
    site.failureCause = MigrationFailureCause.ApiSecretRejected;
    site.startsFail = true;
    await open();

    await button("Try again").click();

    await expect.poll(() => calls.start.mock.calls.length).toBe(1);
    await expect.element(button("Try again")).toBeVisible();
    await expect.element(page.getByText(/Check the API secret/)).toBeVisible();
    await expect
      .element(page.getByRole("heading", { level: 1, name: /across/ }).last())
      .toHaveFocus();
  });

  it("does not cover the reason or its button at 320 px", async () => {
    await page.viewport(320, 568);
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];
    site.failureCause = MigrationFailureCause.ApiSecretRejected;
    await open();
    const source = button("Check the Nightscout address and API secret");
    await expect.element(source).toBeVisible();

    const bottom = source.element().getBoundingClientRect().bottom;
    expect(button("Try again").element().getBoundingClientRect().top).toBeGreaterThan(bottom);
  });

  it("keeps the button to the Nightscout step in its card at 320 px, in a longer language too", async () => {
    await page.viewport(320, 700);
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];
    site.failureCause = MigrationFailureCause.ApiSecretRejected;
    await open();
    const source = button("Check the Nightscout address and API secret");
    await expect.element(source).toBeVisible();
    const element = source.element() as HTMLElement;
    const overflow = () => {
      const around = element.parentElement!.getBoundingClientRect();
      const { left, right } = element.getBoundingClientRect();
      return Math.max(
        around.left - left,
        right - around.right,
        element.scrollWidth - element.clientWidth
      );
    };

    expect(overflow()).toBeLessThanOrEqual(0);
    element.textContent = "Adresse und API-Schlüssel von Nightscout überprüfen";
    expect(overflow()).toBeLessThanOrEqual(0);

    await page.viewport(1280, 900);
    expect(element.getBoundingClientRect().height).toBe(
      button("Try again").element().getBoundingClientRect().height
    );
  });

  it("goes to the Nightscout step after a refused secret, and starts again from there", async () => {
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];
    site.failureCause = MigrationFailureCause.ApiSecretRejected;
    await open();
    await expect.element(page.getByText(/Check the API secret/)).toBeVisible();

    await button("Check the Nightscout address and API secret").click();
    await expect.element(step(3)).toBeVisible();
    await button("Stub: complete").click();
    await button("Continue").click();

    await expect.element(step(5)).toBeVisible();
    expect(calls.start).toHaveBeenCalledOnce();
  });

  it("offers no Try again when Nightscout is not saved, since it could start nothing", async () => {
    site.runs = [{ id: "job-1", state: MigrationJobState.Running }];
    await open();
    await expect.element(step(5)).toBeVisible();

    site.runs = [{ id: "job-1", state: MigrationJobState.Failed }];

    await expect
      .element(page.getByText("The import stopped before it finished. Start it again."), {
        timeout: 8000,
      })
      .toBeVisible();
    await expect.element(button("Try again")).not.toBeInTheDocument();
  });
});

describe("another API secret after an import that copied nothing", () => {
  beforeEach(() => {
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Completed, documentsMigrated: 0 }];
    site.hasFailures = true;
    // Setup would be recorded as complete at the end, and then it does not open again.
    site.refusesCompletion = true;
  });

  it("shows how it ended when setup only opens again, and starts none", async () => {
    await open();

    await expect.element(step(6)).toBeVisible();
    await expect.element(page.getByText(/Nothing was copied from Nightscout/)).toBeVisible();
    expect(calls.start).not.toHaveBeenCalled();
  });

  it("starts one import once Nightscout was saved again, and no second one beside it", async () => {
    const view = await open();
    await page.getByRole("button", { name: /Connect Nightscout/ }).click();
    await expect.element(step(3)).toBeVisible();
    expect(calls.start).not.toHaveBeenCalled();
    await button("Stub: complete").click();
    await expect.element(step(4)).toBeVisible();
    await button("Continue").click();

    await expect.element(page.getByText("40%")).toBeVisible();
    expect(site.runs.map(({ id }) => id)).toEqual(["job-2", "job-1"]);
    await view.unmount();

    await open();
    await expect.element(copying()).toMatchTextContent(/still running/);
    expect(calls.start).toHaveBeenCalledOnce();
  });
});

describe("another Nightscout address after an import", () => {
  async function importFrom(address: string) {
    site.address = address;
    await connectNightscout();
    await button("Continue").click();
    await expect.element(step(5)).toBeVisible();
  }

  async function saveAddress(address: string) {
    await page.getByRole("button", { name: /Connect Nightscout/ }).click();
    await expect.element(step(3)).toBeVisible();
    site.address = address;
    await button("Stub: complete").click();
    await expect.element(step(4)).toBeVisible();
  }

  const starts = () => site.runs.map(({ from }) => from).reverse();

  it("starts an import of the new address, and not one more for the same one", async () => {
    await open();
    await importFrom("a.example");
    site.runs[0].state = MigrationJobState.Completed;
    await expect.element(page.getByText("100%")).toBeVisible();

    await saveAddress("a.example");
    await button("Continue").click();
    await expect.element(page.getByText("100%")).toBeVisible();
    expect(starts()).toEqual(["a.example"]);

    await saveAddress("b.example");
    await button("Continue").click();
    await expect.element(page.getByText("40%")).toBeVisible();
    expect(starts()).toEqual(["a.example", "b.example"]);
  });

  it.each([MigrationJobState.Completed, MigrationJobState.Failed])(
    "opens in another browser before the new import when the old one is %s",
    async (state) => {
      site.connectors = { nightscout: true };
      site.runs = [{ id: "job-1", state, from: "a.example" }];
      site.address = "b.example";

      await open();

      await expect.element(step(4)).toBeVisible();
      await expect.element(done()).toMatchTextContent(/The import starts after this step/);
      await button("Continue").click();
      await expect.element(page.getByText("40%")).toBeVisible();
      expect(starts()).toEqual(["a.example", "b.example"]);
    }
  );

  it("does not show an import of the old address that still runs as the new one", async () => {
    site.connectors = { nightscout: true };
    site.runs = [{ id: "job-1", state: MigrationJobState.Running, from: "a.example" }];
    site.address = "b.example";
    await open();
    await button("Continue").click();

    await expect.element(step(5)).toBeVisible();
    await expect.element(page.getByText(/could not start the import/)).toBeVisible();
    await expect.element(page.getByText("40%")).not.toBeInTheDocument();
    site.runs[0].state = MigrationJobState.Completed;
    await button("Try again").click();

    await expect.element(page.getByText("40%")).toBeVisible();
    expect(starts()).toEqual(["a.example", "b.example"]);
  });
});

describe("the end of a tab that connected nothing", () => {
  async function skipSource(meanwhile: () => void) {
    await open();
    await toPath();
    await button("Continue").click();
    await button("Continue").click();
    await expect.element(button("Stub: skip")).toBeVisible();
    meanwhile();
    await button("Stub: skip").click();
    await expect.element(step(6)).toBeVisible();
  }
  const nothing = () => page.getByText(/have not connected a data source yet/);

  it.each([
    ["a service", () => (site.connectors = { dexcom: true }), /Your data source is saved/],
    ["an app", () => (site.appSends = true), /phone app is sending readings/],
  ])("says that another browser connected %s", async (_, meanwhile, says) => {
    await skipSource(meanwhile);

    await expect.element(page.getByText(says)).toBeVisible();
    await expect.element(nothing()).not.toBeInTheDocument();
  });

  it.each([
    ["nothing is connected", () => {}],
    ["a service has no sign-in yet", () => (site.connectors = { dexcom: false })],
  ])("says that there is no source when %s", async (_, meanwhile) => {
    await skipSource(meanwhile);

    await expect.element(nothing()).toBeVisible();
  });

  it.each([
    ["the site cannot be asked", () => (site.connectorsUnreadable = true)],
    ["Nightscout has no API secret", () => (site.connectors = { nightscout: false })],
  ])("claims nothing when %s", async (_, meanwhile) => {
    await skipSource(meanwhile);

    await expect
      .element(page.getByText("You can connect a data source from Settings at any time."))
      .toBeVisible();
    await expect.element(nothing()).not.toBeInTheDocument();
  });
});

describe("a reload while a source is being connected", () => {
  it.each([
    ["the sign-in of the source was not saved", { dexcom: false }, false],
    ["another source is connected already", { glooko: true }, false],
    ["an app sends already", {}, true],
  ])("stays on the source when %s", async (_, connectors, appSends) => {
    const view = await open();
    await chooseDexcom();
    const session = kept();
    await view.unmount();
    Object.assign(site, { connectors, appSends });

    await open(session);

    await expect.element(step(5)).toBeVisible();
    await expect.element(page.getByTestId("connector-id")).toMatchTextContent("dexcom");
    expect(calls.record).not.toHaveBeenCalled();
  });

  it("stays on Nightscout when its sign-in was not saved", async () => {
    const view = await open();
    await toPath();
    await page.getByRole("radio", { name: /Migrate .*Nightscout data/ }).click();
    await button("Continue").click();
    await expect.element(step(3)).toBeVisible();
    const session = kept();
    await view.unmount();
    site.connectors = { nightscout: false };

    await open(session);

    await expect.element(step(3)).toBeVisible();
    await expect.element(done()).not.toBeInTheDocument();
  });
});

describe("setup closed before the import", () => {
  it("promises no import when it cannot tell whether there is one", async () => {
    site.connectors = { nightscout: true };
    site.historyUnreadable = true;

    await open();

    await expect.element(step(4)).toBeVisible();
    await expect.element(done()).toMatchTextContent(/^Nightscout is already connected\.$/);
  });

  it("says nothing of an import on the path without one", async () => {
    const view = await open();
    await connectNightscout();
    await button("Back").click();
    await button("Back").click();
    await page.getByRole("radio", { name: /Start with a blank slate/ }).click();
    await button("Continue").click();
    await expect.element(step(3)).toBeVisible();
    const session = kept();
    await view.unmount();

    await open(session);

    await expect.element(step(3)).toBeVisible();
    await expect.element(page.getByText("Fresh start", { exact: true })).toBeVisible();
    await expect.element(done()).not.toBeInTheDocument();
  });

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
    await expect.element(copying()).toMatchTextContent(/still running/);
    await laptopAgain.unmount();

    site.recentDataReady = true;
    const phoneAgain = await open();
    await expect.poll(() => site.completed).toBe(true);
    await phoneAgain.unmount();

    await open(laptopKept);
    await expect.element(anyStep()).not.toBeInTheDocument();
    expect(calls.start).toHaveBeenCalledOnce();
  });

  it("brings a tab that is still on the first question to where the other one got", async () => {
    const view = await open();
    await expect.element(step(1)).toBeVisible();
    const session = kept();
    await view.unmount();
    site.connectors = { nightscout: true };

    await open(session);

    await expect.element(step(4)).toBeVisible();
    await expect.element(done()).toBeVisible();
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
