import { describe, it, expect, vi, beforeEach } from "vitest";
import { MigrationJobState } from "#lib/api/index.js";
import type { MigrationJobInfo } from "#lib/api/index.js";

let history: MigrationJobInfo[] = [];
const startSpy = vi.fn();

// The factory is hoisted above every declaration in this file, so it may only read `history`
// and `startSpy` lazily, from inside the functions it returns.
vi.mock("#lib/api/generated/migrations.generated.remote.js", () => ({
  getHistory: () => createQueryResource(() => Promise.resolve(history)),
  startFromConnector: (connectorName: string) => startSpy(connectorName),
}));

import { lastMigration, resumeMigration, startOrResumeMigration } from "./migration-session";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";

const run = (id: string, state: MigrationJobState): MigrationJobInfo => ({ id, state });
const copiedNothing = (id: string): MigrationJobInfo => ({
  ...run(id, MigrationJobState.Completed),
  hasFailures: true,
  documentsMigrated: 0,
});

describe("startOrResumeMigration", () => {
  beforeEach(() => {
    startSpy.mockReset();
    history = [];
  });

  it.each([MigrationJobState.Pending, MigrationJobState.Running, MigrationJobState.Completed])(
    "starts no second import beside one that is %s, whoever started it",
    async (state) => {
      history = [run("other-browser", state)];

      expect(await startOrResumeMigration("nightscout")).toBe("other-browser");
      expect(startSpy).not.toHaveBeenCalled();
    }
  );

  it("follows the running import before one that finished", async () => {
    history = [
      run("finished", MigrationJobState.Completed),
      run("running", MigrationJobState.Running),
    ];

    expect(await startOrResumeMigration("nightscout")).toBe("running");
  });

  it.each([
    ["there is none", []],
    ["the last one failed", [run("first", MigrationJobState.Failed)]],
    ["the last one was canceled", [run("first", MigrationJobState.Cancelled)]],
    ["the last one was interrupted", [run("first", MigrationJobState.Interrupted)]],
    ["the last one copied nothing", [copiedNothing("first")]],
  ])("starts an import when %s", async (_, runs) => {
    history = runs;
    startSpy.mockResolvedValue({ id: "new" });

    expect(await startOrResumeMigration("nightscout")).toBe("new");
    expect(startSpy).toHaveBeenCalledExactlyOnceWith("nightscout");
  });

  it("follows the import that another browser started in the same moment", async () => {
    startSpy.mockImplementation(async () => {
      history = [run("other-browser", MigrationJobState.Pending)];
      throw new Error("already running");
    });

    expect(await startOrResumeMigration("nightscout")).toBe("other-browser");
  });

  it.each([
    [
      "one that runs",
      [run("kept", MigrationJobState.Running), copiedNothing("first")],
    ],
    [
      "one that left something out",
      [{ ...run("kept", MigrationJobState.Completed), hasFailures: true, documentsMigrated: 4 }],
    ],
    [
      "one from a Nightscout that held nothing",
      [{ ...run("kept", MigrationJobState.Completed), hasFailures: false, documentsMigrated: 0 }],
    ],
    [
      "an older one that copied something",
      [copiedNothing("second"), run("kept", MigrationJobState.Completed)],
    ],
  ])("starts none beside %s", async (_, runs) => {
    history = runs;

    expect(await startOrResumeMigration("nightscout")).toBe("kept");
    expect(startSpy).not.toHaveBeenCalled();
  });

  it("does not show an import that copied nothing in place of why the new one could not start", async () => {
    history = [copiedNothing("first")];
    startSpy.mockRejectedValue(new Error("no address"));

    await expect(startOrResumeMigration("nightscout")).rejects.toThrow("no address");
    expect(await lastMigration()).toEqual({ id: "first", stopped: true });
  });

  it("starts nothing when setup only opens again after an import that copied nothing", async () => {
    history = [copiedNothing("first")];

    expect(await resumeMigration()).toBe("first");
    expect(startSpy).not.toHaveBeenCalled();
  });

  it("passes on why an import could not start", async () => {
    startSpy.mockRejectedValue(new Error("no address"));

    await expect(startOrResumeMigration("nightscout")).rejects.toThrow("no address");
  });
});

describe("lastMigration", () => {
  it("shows the last import that stopped, but none of a Nightscout that was replaced", async () => {
    const failed = (id: string, isFromSavedNightscout: boolean) => ({
      ...run(id, MigrationJobState.Failed),
      isFromSavedNightscout,
    });
    history = [failed("replaced", false), failed("saved", true)];

    expect(await lastMigration()).toEqual({ id: "saved", stopped: true });
  });
});
