import { describe, expect, it, vi } from "vitest";
import { MigrationJobState } from "#lib/api/index.js";
import type { MigrationJobInfo } from "#lib/api/index.js";
import { resumePoint, type SetupResume, type SiteFacts } from "./setup-resume";
import { setupResumeFor } from "./setup-resume.server";

const connector = (id: string, isConfigured = true) => ({ id, isConfigured });
const run = (state: MigrationJobState, id = "job-1"): MigrationJobInfo => ({ id, state });
const nightscout = [connector("nightscout"), connector("dexcom", false)];
const phoneApp = [{ sourceType: "xdrip" }];
const timezone = "Europe/Oslo";

describe("where setup opens for a browser that kept nothing", () => {
  it.each<[string, SiteFacts, SetupResume | null]>([
    ["a site with nothing", {}, null],
    ["a site with no source and answered units", { timezone }, null],
    [
      "a connector that is offered and not saved",
      { connectors: [connector("dexcom", false)], timezone },
      null,
    ],
    [
      "an import that runs",
      { history: [run(MigrationJobState.Running)], connectors: nightscout },
      { step: "import", jobId: "job-1", live: true, nightscout: true },
    ],
    [
      "an import that waits to start",
      { history: [run(MigrationJobState.Pending)], connectors: nightscout },
      { step: "import", jobId: "job-1", live: true, nightscout: true },
    ],
    [
      "an import that finished",
      { history: [run(MigrationJobState.Completed)], connectors: nightscout },
      { step: "finish", path: "migration", importResult: "complete", nightscout: true },
    ],
    [
      "an import that left something out",
      {
        history: [run(MigrationJobState.Completed)],
        connectors: nightscout,
        outcome: { state: MigrationJobState.Completed, hasFailures: true },
      },
      { step: "finish", path: "migration", importResult: "partial", nightscout: true },
    ],
    [
      "an import that failed after another one",
      {
        history: [
          run(MigrationJobState.Failed, "second"),
          run(MigrationJobState.Cancelled, "first"),
        ],
        connectors: nightscout,
      },
      { step: "import", jobId: "second", live: false, nightscout: true },
    ],
    [
      "an import that failed, with no Nightscout to start it from again",
      { history: [run(MigrationJobState.Failed)], timezone },
      null,
    ],
    ["Nightscout and no import", { connectors: nightscout, timezone }, { step: "units" }],
    [
      "a connected source",
      { connectors: [connector("dexcom")], timezone },
      { step: "finish", path: "fresh", source: "connector-saved" },
    ],
    [
      "a phone app that sends",
      { connectors: [connector("dexcom", false)], dataSources: phoneApp, timezone },
      { step: "finish", path: "fresh", source: "uploader-receiving" },
    ],
    ["data before any answer", { dataSources: phoneApp }, null],
  ])("with %s", (_, site, expected) => {
    expect(resumePoint(site)).toEqual(expected);
  });
});

describe("reading it from the site", () => {
  type Api = Parameters<typeof setupResumeFor>[0];
  const refused = () => Promise.reject(new Error("refused"));
  const api = (answers: {
    history?: () => Promise<unknown>;
    status?: () => Promise<unknown>;
    overview?: () => Promise<unknown>;
    units?: () => Promise<unknown>;
  }) => {
    const getStatus = vi.fn(answers.status ?? refused);
    const calls = {
      migration: { getHistory: answers.history ?? refused, getStatus },
      services: { getServicesOverview: answers.overview ?? refused },
      tenantSettings: { getUnitsAndTimezone: answers.units ?? refused },
    };
    return { calls: calls as unknown as Api, getStatus };
  };

  it("asks how a finished import ended", async () => {
    const { calls, getStatus } = api({
      history: async () => [run(MigrationJobState.Completed)],
      status: async () => ({ state: MigrationJobState.Completed, hasFailures: true }),
      overview: async () => ({ availableConnectors: nightscout, activeDataSources: [] }),
    });

    expect(await setupResumeFor(calls)).toMatchObject({ step: "finish", importResult: "partial" });
    expect(getStatus).toHaveBeenCalledWith("job-1", expect.any(AbortSignal));
  });

  it("reads the connected source and the saved time zone", async () => {
    const { calls, getStatus } = api({
      history: async () => [],
      overview: async () => ({ availableConnectors: [connector("dexcom")], activeDataSources: [] }),
      units: async () => ({ glucoseUnits: "mmol", timezone }),
    });

    expect(await setupResumeFor(calls)).toMatchObject({
      step: "finish",
      source: "connector-saved",
    });
    expect(getStatus).not.toHaveBeenCalled();
  });

  it("still finds the import when the list of sources cannot be read", async () => {
    const { calls } = api({ history: async () => [run(MigrationJobState.Running)] });

    expect(await setupResumeFor(calls)).toMatchObject({ step: "import", jobId: "job-1" });
  });

  it("starts at the first question when nothing can be read", async () => {
    expect(await setupResumeFor(api({}).calls)).toBeNull();
  });
});
