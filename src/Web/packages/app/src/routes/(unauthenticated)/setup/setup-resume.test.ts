import { describe, expect, it } from "vitest";
import { MigrationJobState } from "#lib/api/index.js";
import type { MigrationJobInfo } from "#lib/api/index.js";
import { resumePoint, type SetupResume, type SiteFacts } from "./setup-resume";
import { setupResumeFor } from "./setup-resume.server";

const connector = (connectorName: string, saved: object = {}) => ({
  connectorName,
  hasDatabaseConfig: true,
  isEnabled: true,
  hasSecrets: true,
  ...saved,
});
const offered = { hasDatabaseConfig: false, isEnabled: false, hasSecrets: false };
const run = (state: MigrationJobState, id = "job-1"): MigrationJobInfo => ({ id, state });
const copiedNothing = (id: string): MigrationJobInfo => ({
  ...run(MigrationJobState.Completed, id),
  hasFailures: true,
  documentsMigrated: 0,
});
const nightscout = [connector("nightscout"), connector("dexcom", offered)];
const phoneApp = [{ sourceType: "xdrip", entriesLast24h: 12 }];
const timezone = "Europe/Oslo";

describe("where setup opens for a browser that kept nothing", () => {
  it.each<[string, SiteFacts, SetupResume | null]>([
    ["a site with nothing", {}, null],
    ["a site with no source and answered units", { timezone }, null],
    [
      "a connector that is offered and not saved",
      { connectors: [connector("dexcom", offered)], timezone },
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
        history: [
          { ...run(MigrationJobState.Completed), hasFailures: true, documentsMigrated: 4 },
        ],
        connectors: nightscout,
      },
      { step: "finish", path: "migration", importResult: "partial", nightscout: true },
    ],
    [
      "an import that copied nothing",
      { history: [copiedNothing("job-1")], connectors: nightscout },
      { step: "finish", path: "migration", importResult: "nothing", nightscout: true },
    ],
    [
      "an import that failed after one that copied nothing",
      {
        history: [run(MigrationJobState.Failed, "second"), copiedNothing("first")],
        connectors: nightscout,
      },
      { step: "import", jobId: "second", live: false, nightscout: true },
    ],
    [
      "an import that copied nothing after one that copied something",
      {
        history: [copiedNothing("second"), run(MigrationJobState.Completed, "first")],
        connectors: nightscout,
      },
      { step: "finish", path: "migration", importResult: "complete", nightscout: true },
    ],
    [
      "an import that runs after one that copied nothing",
      {
        history: [run(MigrationJobState.Running, "second"), copiedNothing("first")],
        connectors: nightscout,
      },
      { step: "import", jobId: "second", live: true, nightscout: true },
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
    [
      "Nightscout and no import",
      { history: [], connectors: nightscout, timezone },
      { step: "units", startsImport: true, secret: true },
    ],
    [
      "Nightscout without a secret, and a history that could not be read",
      { connectors: [connector("nightscout", { hasSecrets: false })] },
      { step: "units", startsImport: false, secret: false },
    ],
    [
      "a source whose sign-in was not saved",
      { connectors: [connector("dexcom", { hasSecrets: false })], timezone },
      null,
    ],
    [
      "a source that is turned off",
      { connectors: [connector("dexcom", { isEnabled: false })], timezone },
      null,
    ],
    [
      "an app that no longer sends",
      { dataSources: [{ sourceType: "xdrip", entriesLast24h: 0 }], timezone },
      null,
    ],
    [
      "data that a connector brought",
      { dataSources: [{ sourceType: "x", connectorId: "dexcom", entriesLast24h: 9 }], timezone },
      null,
    ],
    [
      "a connected source",
      { connectors: [connector("dexcom")] },
      { step: "finish", path: "fresh", source: "connector-saved" },
    ],
    [
      "a phone app that sends",
      { connectors: [connector("dexcom", offered)], dataSources: phoneApp, timezone },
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
    connectors?: () => Promise<unknown>;
    sources?: () => Promise<unknown>;
    units?: () => Promise<unknown>;
  }) => {
    const calls = {
      migration: { getHistory: answers.history ?? refused },
      configuration: { getAllConnectorStatus: answers.connectors ?? refused },
      services: { getActiveDataSources: answers.sources ?? refused },
      tenantSettings: { getUnitsAndTimezone: answers.units ?? refused },
    };
    return calls as unknown as Api;
  };

  it("reads how a finished import ended", async () => {
    const calls = api({
      history: async () => [copiedNothing("job-1")],
      connectors: async () => nightscout,
    });

    expect(await setupResumeFor(calls)).toMatchObject({ step: "finish", importResult: "nothing" });
  });

  it("reads the connected source", async () => {
    const calls = api({
      history: async () => [],
      connectors: async () => [connector("dexcom")],
    });

    expect(await setupResumeFor(calls)).toMatchObject({
      step: "finish",
      source: "connector-saved",
    });
  });

  it("reads the app that sends and the saved time zone", async () => {
    const calls = api({
      sources: async () => phoneApp,
      units: async () => ({ glucoseUnits: "mmol", timezone }),
    });

    expect(await setupResumeFor(calls)).toMatchObject({ source: "uploader-receiving" });
  });

  it("still finds the import when the list of sources cannot be read", async () => {
    const calls = api({ history: async () => [run(MigrationJobState.Running)] });

    expect(await setupResumeFor(calls)).toMatchObject({ step: "import", jobId: "job-1" });
  });

  it("starts at the first question when nothing can be read", async () => {
    expect(await setupResumeFor(api({}))).toBeNull();
  });
});
