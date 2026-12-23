import { beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import {
  pendingQuery,
  remoteQuery,
  remoteQueryError,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";

const server = vi.hoisted(() => ({ status: vi.fn() }));

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  getActivationStatus: server.status,
}));

import { activeProfileManager } from "./profile-manager.svelte.js";

const MANAGED = {
  name: "Pump",
  source: "Synced",
  enteredBy: "Uploader",
  dataSource: "glooko-connector",
};

const serve = (status: Record<string, unknown>) =>
  server.status.mockImplementation(() => remoteQuery(() => status));

beforeEach(() => {
  vi.clearAllMocks();
  page.data = { dataSourceLabels: [{ id: "glooko-connector", brandName: "Glooko" }] };
  serve({ profileInUse: { name: "Home", source: "Entered" } });
});

describe("activeProfileManager", () => {
  it.each([
    ["no setting is missing", [], ["*"]],
    ["the profile does not hold the setting", ["insulin_action_time", "absorption_rate"], ["*"]],
    ["the reader cannot read the profile", ["carb_ratio"], ["glucose.read"]],
    ["the reader's scopes are unknown", ["carb_ratio"], undefined],
  ] as const)("sends no request when %s", (_case, settings, granted) => {
    expect(activeProfileManager(settings, granted)).toBeUndefined();
    expect(server.status).not.toHaveBeenCalled();
  });

  it("answers null for a profile that is set here", () => {
    expect(activeProfileManager(["carb_ratio"], ["*"])).toBeNull();
  });

  it("says that nobody manages a profile that does not exist", () => {
    serve({ profileInUse: { name: "Default", source: "None" } });

    expect(activeProfileManager(["carb_ratio"], ["*"])).toBe("nobody");
  });

  it("says that a profile was imported", () => {
    serve({ profileInUse: { name: "Default", source: "Imported" } });

    expect(activeProfileManager(["carb_ratio"], ["*"])).toEqual({
      app: null,
      imported: true,
      profileName: "Default",
    });
  });

  it("names the data source of the managed profile the server says is in use", () => {
    serve({ active: { baseProfileName: "Replaced" }, profileInUse: MANAGED });

    expect(activeProfileManager(["carb_ratio"], ["therapy.read"])).toEqual({
      app: "Glooko",
      imported: false,
      profileName: "Pump",
    });
  });

  it("names the app that entered the profile when there is no data source, else none", () => {
    serve({ profileInUse: { ...MANAGED, dataSource: undefined } });
    expect(activeProfileManager(["targets"], ["*"])).toMatchObject({ app: "Uploader" });

    serve({ profileInUse: { ...MANAGED, dataSource: undefined, enteredBy: undefined } });
    expect(activeProfileManager(["targets"], ["*"])).toEqual({
      app: null,
      imported: false,
      profileName: "Pump",
    });
  });

  it("does not know with a server that does not name the profile in use", () => {
    serve({ active: { baseProfileName: "Pump" }, recordedSwitchesApply: true });

    expect(activeProfileManager(["sensitivity"], ["*"])).toBeUndefined();
  });

  it.each<[string, () => RemoteQueryStub<never>]>([
    ["has not answered", () => pendingQuery()],
    ["failed", () => remoteQueryError(new Error("down"))],
  ])("does not know while the server %s", (_case, query) => {
    server.status.mockImplementation(query);

    expect(activeProfileManager(["basal_schedule"], ["*"])).toBeUndefined();
  });
});
