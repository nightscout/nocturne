import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import { error } from "@sveltejs/kit";
import {
  AapsSettingsNotPermitted,
  ConnectionDirection,
  ConnectionKind,
  ConnectionStatus,
  ConnectorRead,
  ConnectorSourceEnd,
  ConnectorSyncReason,
  ConnectorTimeZoneSource,
  type Connection,
} from "@nocturne/api-client";

let deleteArgs: unknown[];
let deleteImpl: () => Promise<unknown>;
const keepDeviceCredential = vi.hoisted(() => vi.fn(() => Promise.resolve({ success: true })));
const revokeDirectGrant = vi.hoisted(() => vi.fn(() => Promise.resolve()));
const revokeAppGrant = vi.hoisted(() =>
  vi.fn((_grantId: string): Promise<unknown> => Promise.resolve())
);

const acceptOtherPerson = vi.hoisted(() => vi.fn((_args: unknown) => Promise.resolve()));
vi.mock("#lib/api/generated/configurations.generated.remote.js", () => ({ acceptOtherPerson }));
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  deleteConnectionRecords: (args: unknown) => {
    deleteArgs.push(args);
    return deleteImpl();
  },
}));
vi.mock("#lib/api/generated/connectedApps.generated.remote.js", () => ({
  revoke: revokeAppGrant,
}));
vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  revoke: revokeDirectGrant,
  keep: keepDeviceCredential,
}));

const toastSuccess = vi.hoisted(() => vi.fn());
vi.mock("svelte-sonner", () => ({ toast: { success: toastSuccess } }));

import ConnectionDetailDialog from "./ConnectionDetailDialog.svelte";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

const ownGrant = "11111111-1111-1111-1111-111111111111";
const otherGrant = "22222222-2222-2222-2222-222222222222";

const token: Connection = {
  id: `token:${ownGrant}`,
  kind: ConnectionKind.Token,
  direction: ConnectionDirection.Sends,
  status: ConnectionStatus.Active,
  name: "Phone uploader",
  recordCounts: { Glucose: 2, Boluses: 1 },
  credentials: [{ grantId: ownGrant, label: "Phone uploader", hasDetails: true, canRevoke: true }],
  streams: [],
  canDeleteRecords: true,
};

const waitsForAPerson: Connection = {
  id: "connector:eversense",
  kind: ConnectionKind.Connector,
  direction: ConnectionDirection.Fetches,
  status: ConnectionStatus.Error,
  name: "Eversense",
  connectorId: "eversense",
  errorReason: ConnectorSyncReason.OtherPersonListed,
  otherPerson: { id: "p2", name: "Bob" },
};

/** What the viewer may do: manage the site's settings, only set up data sources, or neither. */
const SETTINGS = { canManage: true, canSetUp: true };
const CARETAKER = { canManage: false, canSetUp: true };
const VIEWER = { canManage: false, canSetUp: false };

async function renderDialog(
  connection: Connection,
  access: { canManage: boolean; canSetUp: boolean },
  signInRequired = false,
  onQuickSync: (connectorId: string) => void = () => {}
) {
  return render(ConnectionDetailDialog, {
    props: {
      open: true,
      connection,
      windowDays: 30,
      activeWithinMinutes: 15,
      ...access,
      signInRequired,
      onQuickSync,
      onDeleteStream: () => {},
    },
  });
}

function signInRefusal() {
  return Object.assign(new Error("http"), {
    status: 403,
    body: { message: "Sign in to do this.", code: "sign_in_required" },
  });
}

describe("ConnectionDetailDialog", () => {
  beforeEach(() => {
    deleteArgs = [];
    deleteImpl = () => Promise.resolve({ success: true, totalDeleted: 3 });
    toastSuccess.mockClear();
  });

  it("deletes the records of the viewer's own credentials after the typed confirmation", async () => {
    await renderDialog(token, SETTINGS);

    await page.getByRole("button", { name: "Delete data..." }).click();
    const confirm = page.getByRole("button", { name: "Delete all data" });
    await expect.element(confirm).toBeDisabled();
    await page.getByRole("textbox").fill("DELETE");
    await confirm.click();

    await expect.poll(() => deleteArgs).toEqual([{ grantIds: [ownGrant], allowReimport: false }]);
    await expect
      .poll(() => toastSuccess.mock.calls)
      .toEqual([["Deleted 3 records from Phone uploader"]]);
  });

  it("asks whose data to use when the account shows a different person, then syncs", async () => {
    const onQuickSync = vi.fn();
    await renderDialog(waitsForAPerson, CARETAKER, false, onQuickSync);

    await expect.element(page.getByText(/now shows Bob\./)).toBeVisible();
    await page.getByRole("button", { name: "Use this person" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Use this person" }).click();

    await expect
      .poll(() => acceptOtherPerson.mock.calls)
      .toEqual([[{ connectorName: "eversense", request: { personId: "p2" } }]]);
    await expect.poll(() => onQuickSync.mock.calls).toEqual([["eversense"]]);
  });

  it("does not ask a viewer who cannot set up connectors", async () => {
    await renderDialog(waitsForAPerson, VIEWER);

    await expect.element(page.getByText(/different person/)).toBeVisible();
    expect(page.getByRole("button", { name: "Use this person" }).elements()).toHaveLength(0);
  });

  it("allows re-import when the option is checked", async () => {
    await renderDialog(token, SETTINGS);

    await page.getByRole("button", { name: "Delete data..." }).click();
    await page.getByRole("checkbox", { name: /Allow re-import/ }).click();
    await page.getByRole("textbox").fill("DELETE");
    await page.getByRole("button", { name: "Delete and allow re-import" }).click();

    await expect.poll(() => deleteArgs).toEqual([{ grantIds: [ownGrant], allowReimport: true }]);
  });

  it("offers the delete for an own connection with no records in the window", async () => {
    await renderDialog(
      {
        ...token,
        direction: ConnectionDirection.NoRecords,
        recordCounts: {},
      },
      SETTINGS
    );

    await expect.element(page.getByRole("button", { name: "Delete data..." })).toBeVisible();
  });

  it("says a refused delete is about the credential, not about missing records", async () => {
    deleteImpl = async () => error(404, "Not found");
    await renderDialog(token, SETTINGS);

    await page.getByRole("button", { name: "Delete data..." }).click();
    await page.getByRole("textbox").fill("DELETE");
    await page.getByRole("button", { name: "Delete all data" }).click();

    await expect.element(page.getByText("You cannot delete this data")).toBeInTheDocument();
    await expect
      .element(page.getByText("A credential of this connection is not yours, or it was removed."))
      .toBeInTheDocument();
    expect(toastSuccess).not.toHaveBeenCalled();
  });

  it("offers no delete when the server finds a credential of the connection that is not the viewer's, listed or not", async () => {
    await renderDialog({ ...token, canDeleteRecords: false }, SETTINGS);

    await expect.element(page.getByText("Phone uploader").first()).toBeVisible();
    expect(page.getByRole("button", { name: "Delete data..." }).elements()).toHaveLength(0);
  });

  it("offers no delete for a connection with another member's credential", async () => {
    await renderDialog(
      {
        ...token,
        canDeleteRecords: false,
        credentials: [
          ...token.credentials!,
          { grantId: otherGrant, label: "Theirs", hasDetails: false },
        ],
      },
      SETTINGS
    );

    await expect.element(page.getByText("Belongs to another member")).toBeVisible();
    expect(page.getByRole("button", { name: "Delete data..." }).elements()).toHaveLength(0);
  });

  it("offers no delete to a viewer who cannot manage connections", async () => {
    await renderDialog(token, VIEWER);

    await expect.element(page.getByText("Phone uploader").first()).toBeVisible();
    expect(page.getByRole("button", { name: "Delete data..." }).elements()).toHaveLength(0);
  });

  it("offers no connection delete for a connector, whose records go by data source", async () => {
    await renderDialog(
      {
        id: "connector:dexcom",
        kind: ConnectionKind.Connector,
        direction: ConnectionDirection.Fetches,
        status: ConnectionStatus.Active,
        name: "Dexcom",
        connectorId: "dexcom",
        recordCounts: { Glucose: 10 },
        credentials: [],
        streams: [],
      },
      SETTINGS
    );

    await expect.element(page.getByText("Dexcom").first()).toBeVisible();
    expect(page.getByRole("button", { name: "Delete data..." }).elements()).toHaveLength(0);
  });

  const dexcom: Connection = {
    id: "connector:dexcom",
    kind: ConnectionKind.Connector,
    direction: ConnectionDirection.Fetches,
    status: ConnectionStatus.Active,
    name: "Dexcom",
    connectorId: "dexcom",
    recordCounts: { Glucose: 10 },
    credentials: [],
    streams: [],
  };

  it("offers a caretaker and a settings holder configure and sync on a connector", async () => {
    for (const access of [CARETAKER, SETTINGS]) {
      const dialog = await renderDialog(dexcom, access);

      await expect.element(page.getByRole("link", { name: "Configure" })).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Sync now" })).toBeVisible();
      dialog.unmount();
    }
  });

  it("offers a viewer neither configure nor sync on a connector", async () => {
    await renderDialog(dexcom, VIEWER);

    await expect.element(page.getByText("Dexcom").first()).toBeVisible();
    expect(page.getByRole("link", { name: "Configure" }).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Sync now" }).elements()).toHaveLength(0);
  });

  it("names the read that failed after the error", async () => {
    await renderDialog(
      {
        ...dexcom,
        status: ConnectionStatus.Error,
        errorReason: ConnectorSyncReason.SourceUnavailable,
        errorRead: { read: ConnectorRead.Treatments, status: 503 },
      },
      SETTINGS
    );

    await expect.element(page.getByText("(Treatments, 503)")).toBeVisible();
  });

  it("says that the source ended beside why the sync failed", async () => {
    await renderDialog(
      {
        ...dexcom,
        status: ConnectionStatus.Error,
        errorReason: ConnectorSyncReason.SourceUnreachable,
        sourceEnd: ConnectorSourceEnd.MyLifeCloud,
      },
      SETTINGS
    );

    await expect
      .element(page.getByText(/The service did not answer.*mylife Cloud ends/))
      .toBeVisible();
  });

  it("says a stopped connector syncs but brings no readings", async () => {
    await renderDialog({ ...dexcom, status: ConnectionStatus.Stopped }, SETTINGS);

    await expect
      .element(
        page.getByText("The sync works, but the source sends no glucose readings.", {
          exact: false,
        })
      )
      .toBeVisible();
  });

  it("names the time zone a connector read its source in, and where it came from", async () => {
    await renderDialog(
      { ...dexcom, timeZone: { id: "America/Denver", source: ConnectorTimeZoneSource.TenantZone } },
      SETTINGS
    );

    await expect.element(page.getByText("America/Denver")).toBeVisible();
    await expect.element(page.getByText("(from your Timezone setting)")).toBeVisible();
  });

  it("says when the time zone came from the time zone history", async () => {
    await renderDialog(
      {
        ...dexcom,
        timeZone: { id: "America/Los_Angeles", source: ConnectorTimeZoneSource.TenantTimeline },
      },
      SETTINGS
    );

    await expect.element(page.getByText("America/Los_Angeles")).toBeVisible();
    await expect.element(page.getByText("(from your Timezone history)")).toBeVisible();
  });

  it("says when a connector had no time zone to read its source in", async () => {
    await renderDialog(
      { ...dexcom, timeZone: { id: "UTC", source: ConnectorTimeZoneSource.Utc } },
      SETTINGS
    );

    await expect.element(page.getByText("(no time zone is set)")).toBeVisible();
  });

  it("names a type the token of the connector has no right to read", async () => {
    await renderDialog({ ...dexcom, typesNotPermitted: ["PatientDevices"] }, SETTINGS);

    await expect.element(page.getByText(/The token has no right to read devices/)).toBeVisible();
  });

  it.each([
    [SETTINGS, 1],
    [CARETAKER, 0],
    [VIEWER, 0],
  ])(
    "tells how to add an access token to a person who may change the address: %o",
    async (access, steps) => {
      await renderDialog(
        { ...dexcom, aapsSettingsNotPermitted: AapsSettingsNotPermitted.NoToken },
        access
      );

      await expect.element(page.getByText(/this connector has none/)).toBeVisible();
      expect(page.getByText(/Open Admin Tools/).elements()).toHaveLength(steps);
    }
  );

  it("shows no time zone for a connector that records none", async () => {
    await renderDialog(dexcom, SETTINGS);

    await expect.element(page.getByText("Dexcom").first()).toBeVisible();
    expect(page.getByText("Time zone").elements()).toHaveLength(0);
  });

  it("names the last upload from the pump beside a good sync", async () => {
    await renderDialog(
      {
        ...dexcom,
        lastSyncAt: new Date().toISOString(),
        lastPumpUploadAt: new Date(Date.now() - 6 * 3_600_000).toISOString(),
      },
      SETTINGS
    );

    await expect
      .element(page.getByText(/^\s*Last upload from the pump\s+6h ago\s*$/))
      .toBeVisible();
  });

  it("shows no pump upload for a connector that records none", async () => {
    await renderDialog(dexcom, SETTINGS);

    await expect.element(page.getByText("Dexcom").first()).toBeVisible();
    expect(page.getByText("Last upload from the pump").elements()).toHaveLength(0);
  });

  it("tells a caretaker why the data delete is not theirs", async () => {
    await renderDialog(token, CARETAKER);

    await expect
      .element(page.getByTestId("connection-delete-reason"))
      .toMatchTextContent(
        "Only members who can manage this site's settings can delete synced data."
      );
    expect(page.getByRole("button", { name: "Delete data..." }).elements()).toHaveLength(0);
  });

  it("gives a settings holder the data delete and a viewer no reason", async () => {
    const settings = await renderDialog(token, SETTINGS);
    await expect.element(page.getByRole("button", { name: "Delete data..." })).toBeVisible();
    expect(page.getByTestId("connection-delete-reason").elements()).toHaveLength(0);
    settings.unmount();

    await renderDialog(token, VIEWER);
    await expect.element(page.getByText("Phone uploader").first()).toBeVisible();
    expect(page.getByTestId("connection-delete-reason").elements()).toHaveLength(0);
  });

  describe("a device credential a member set up", () => {
    const campGrant = "33333333-3333-3333-3333-333333333333";

    function camp(credential: Partial<NonNullable<Connection["credentials"]>[number]>): Connection {
      return {
        ...token,
        id: `token:${campGrant}`,
        name: "Camp uploader",
        canDeleteRecords: false,
        credentials: [
          {
            grantId: campGrant,
            label: "Camp uploader",
            hasDetails: false,
            stopsAt: "2026-12-02T00:00:00Z",
            setUpByName: "Sam",
            ...credential,
          },
        ],
      };
    }

    beforeEach(() => keepDeviceCredential.mockClear());

    afterEach(() => {
      vi.restoreAllMocks();
      confirmIdentity.settle(false);
    });

    it("says when it stops and who set it up", async () => {
      await renderDialog(camp({ hasStopped: false }), SETTINGS);

      await expect
        .element(page.getByTestId("credential-stop"))
        .toMatchTextContent(/^Stops on .+\. Sam set it up\.$/);
    });

    it("says when it stopped, in the warning tone", async () => {
      await renderDialog(camp({ hasStopped: true }), SETTINGS);

      const line = page.getByTestId("credential-stop");
      await expect.element(line).toMatchTextContent(/^Stopped on .+\. Sam set it up\.$/);
      await expect.element(line).toHaveClass(/text-warning/);
    });

    it("keeps it when the API says the viewer may", async () => {
      await renderDialog(camp({ canKeep: true }), SETTINGS);

      await page.getByRole("button", { name: "Keep this connection" }).click();

      await expect.poll(() => keepDeviceCredential.mock.calls).toEqual([[campGrant]]);
      expect(toastSuccess).toHaveBeenCalledWith("Connection kept.");
    });

    it("asks a session opened from a sign-in link to sign in, and does not offer the keep", async () => {
      await renderDialog(camp({ canKeep: true }), SETTINGS, true);

      await expect.element(page.getByText("Sign in again to change this access.")).toBeVisible();
      await expect
        .element(page.getByRole("button", { name: "Keep this connection" }))
        .toBeDisabled();
    });

    it("opens the sign-in prompt when the server refuses the keep for that reason", async () => {
      const prompt = vi.spyOn(confirmIdentity, "request").mockResolvedValue(false);
      keepDeviceCredential.mockRejectedValueOnce(signInRefusal());
      await renderDialog(camp({ canKeep: true }), SETTINGS);

      await page.getByRole("button", { name: "Keep this connection" }).click();

      await expect.poll(() => keepDeviceCredential.mock.calls).toEqual([[campGrant]]);
      await expect.poll(() => prompt.mock.calls.length).toBe(1);
      expect(toastSuccess).not.toHaveBeenCalled();
    });

    it("shows no keep control when the API says the viewer may not", async () => {
      await renderDialog(camp({ canKeep: false }), SETTINGS);

      await expect.element(page.getByTestId("credential-stop")).toBeVisible();
      await expect
        .element(page.getByRole("button", { name: "Keep this connection" }))
        .not.toBeInTheDocument();
    });
  });

  describe("a token of the site", () => {
    const siteGrant = "55555555-5555-5555-5555-555555555555";

    function siteToken(
      credential: Partial<NonNullable<Connection["credentials"]>[number]>
    ): Connection {
      return {
        ...token,
        id: `token:${siteGrant}`,
        name: "LoopFollow",
        direction: ConnectionDirection.NoRecords,
        recordCounts: {},
        canDeleteRecords: false,
        credentials: [
          { grantId: siteGrant, label: "LoopFollow", isSiteToken: true, ...credential },
        ],
      };
    }

    it("is shown in full and revoked by a viewer who manages it", async () => {
      await renderDialog(
        siteToken({ hasDetails: true, canRevoke: true, scopes: ["glucose.read"] }),
        SETTINGS
      );

      await expect.element(page.getByText("Belongs to this site")).toBeVisible();
      await expect.element(page.getByText("1 permission")).toBeVisible();
      await page.getByRole("button", { name: "Revoke" }).click();
      await page.getByRole("alertdialog").getByRole("button", { name: "Revoke" }).click();

      await expect.poll(() => revokeDirectGrant.mock.calls).toEqual([[siteGrant]]);
    });

    it("gives any other viewer its owner alone", async () => {
      await renderDialog(siteToken({ hasDetails: false, canRevoke: false }), SETTINGS);

      await expect.element(page.getByText("Belongs to this site")).toBeVisible();
      expect(page.getByText("Belongs to another member").elements()).toHaveLength(0);
      expect(page.getByText("No permissions").elements()).toHaveLength(0);
      expect(page.getByRole("button", { name: "Revoke" }).elements()).toHaveLength(0);
    });
  });

  describe("revoking an app's access", () => {
    const appGrant = "44444444-4444-4444-4444-444444444444";
    const app: Connection = {
      id: `app:${appGrant}`,
      kind: ConnectionKind.App,
      direction: ConnectionDirection.Sends,
      status: ConnectionStatus.Active,
      name: "Prelude",
      recordCounts: { Glucose: 2 },
      credentials: [{ grantId: appGrant, label: "Phone", hasDetails: true, canRevoke: true }],
      streams: [],
    };

    beforeEach(() => {
      revokeAppGrant.mockReset();
      revokeAppGrant.mockResolvedValue(undefined);
    });

    afterEach(() => {
      vi.restoreAllMocks();
      confirmIdentity.settle(false);
    });

    it("asks a session opened from a sign-in link to sign in, and does not offer the revoke", async () => {
      await renderDialog(app, SETTINGS, true);

      await expect.element(page.getByText("Sign in again to change this access.")).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Revoke" })).toBeDisabled();
    });

    it("offers the revoke to the person's own sign-in", async () => {
      await renderDialog(app, SETTINGS);

      await expect.element(page.getByRole("button", { name: "Revoke" })).toBeEnabled();
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
    });

    it("opens the sign-in prompt when the server refuses the revoke for that reason", async () => {
      const prompt = vi.spyOn(confirmIdentity, "request").mockResolvedValue(false);
      revokeAppGrant.mockRejectedValue(signInRefusal());
      await renderDialog(app, SETTINGS);

      await page.getByRole("button", { name: "Revoke" }).click();
      await page.getByRole("alertdialog").getByRole("button", { name: "Revoke" }).click();

      await expect.poll(() => revokeAppGrant.mock.calls).toEqual([[appGrant]]);
      await expect.poll(() => prompt.mock.calls.length).toBe(1);
      expect(toastSuccess).not.toHaveBeenCalled();
    });
  });
});

describe("latest records", () => {
  it("links any viewer to the page of this connection", async () => {
    await renderDialog(token, VIEWER);

    await expect
      .element(page.getByRole("link", { name: "Latest records" }))
      .toHaveAttribute("href", `/settings/connectors/latest-records?source=token%3A${ownGrant}`);
  });
});
