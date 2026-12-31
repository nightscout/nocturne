import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage, userEvent } from "vitest/browser";
import { tick } from "svelte";
import { error } from "@sveltejs/kit";
import { toast } from "svelte-sonner";
import { page } from "$app/state";
import ConnectorsPage from "./+page.svelte";
import { signInAddress } from "#lib/navigation/sign-in-address.js";
import { safeReturnUrl } from "#lib/navigation/safe-return-url.js";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";
import { TOKEN_APPS } from "#lib/constants/token-apps.js";
import WithTooltipProvider from "#lib/test-stubs/WithTooltipProvider.test-stub.svelte";
import {
  ConnectionDirection,
  ConnectionKind,
  ConnectionStatus,
  ConnectorSyncReason,
  SyncPhase,
  GoogleHealthConnectionState,
  OAuthClientIdentity,
  type Connection,
  type ConnectionsOverview,
  ApiException,
} from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  connections: vi.fn(),
  refreshConnections: vi.fn().mockResolvedValue(undefined),
  googleHealth: vi.fn(),
  refreshGoogleHealth: vi.fn().mockResolvedValue(undefined),
  refreshOverview: vi.fn().mockResolvedValue(undefined),
  refreshStatuses: vi.fn().mockResolvedValue(undefined),
  overview: vi.fn(),
  statuses: vi.fn(),
  revokeApp: vi.fn().mockResolvedValue({ success: true }),
  revokeToken: vi.fn().mockResolvedValue({ success: true }),
  triggerSync: vi.fn().mockResolvedValue({ success: true }),
  createToken: vi.fn().mockResolvedValue({ id: "grant-new", token: "noc_new" }),
  syncProgress: {} as Record<string, unknown>,
  delegableScopes: ["health.read", "health.readwrite"],
}));

// The router keeps page.url and shows the new address in page.shallow.
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  replaceState: (url: URL) => {
    Object.assign(page, { shallow: { url: new URL(url) } });
  },
}));
vi.mock("#lib/api/generated/googleHealths.generated.remote.js", () => ({
  getGoogleHealth: mocks.googleHealth,
}));
vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () => remoteQuery(() => mocks.statuses(), { refresh: mocks.refreshStatuses }),
  dismissUnread: vi.fn(),
}));
vi.mock("#lib/api/generated/services.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/api/generated/services.generated.remote.js")>()),
  getConnections: mocks.connections,
  getServicesOverview: mocks.overview,
  getConnectorCapabilities: () => remoteQuery(() => null),
  triggerConnectorSync: mocks.triggerSync,
  deleteDataSourceData: vi.fn(),
}));
vi.mock("#lib/api/generated/connectedApps.generated.remote.js", () => ({
  revoke: mocks.revokeApp,
}));
vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  create: mocks.createToken,
  revoke: mocks.revokeToken,
  keep: vi.fn(),
  getScopeOptions: () =>
    remoteQuery(() => ({
      delegableScopes: mocks.delegableScopes,
    })),
}));
vi.mock("#lib/api/generated/clientDevices.generated.remote.js", () => ({
  getDevices: () => remoteQuery(() => []),
  getCapabilityCatalog: () => remoteQuery(() => ({ kinds: [], capabilities: [] })),
  rename: vi.fn(),
  revoke: vi.fn(),
}));
vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => ({
    get syncProgressByConnector() {
      return mocks.syncProgress;
    },
  }),
}));

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString();

const xdrip: Connection = {
  id: "app:xdrip",
  kind: ConnectionKind.App,
  direction: ConnectionDirection.Sends,
  status: ConnectionStatus.Active,
  name: "xDrip+",
  identity: OAuthClientIdentity.Verified,
  lastRecordAt: minutesAgo(3),
  totalRecords: 8640,
  recordCounts: { Glucose: 8600, Boluses: 40 },
  streams: [
    {
      key: "xdrip-dexcom-g7",
      device: "xDrip-DexcomG7",
      name: "xDrip+",
      recordCounts: { Glucose: 8600, Boluses: 40 },
      totalRecords: 8640,
      lastRecordAt: minutesAgo(3),
      canDelete: false,
    },
  ],
  credentials: [
    {
      grantId: "grant-own",
      label: "Pixel 9",
      scopes: ["glucose.readwrite", "treatments.read"],
      createdAt: "2026-01-02T00:00:00Z",
      deviceCount: 2,
      hasDetails: true,
      canRevoke: true,
    },
    {
      grantId: "grant-other",
      label: "Partner phone",
      scopes: [],
      createdAt: "2026-01-03T00:00:00Z",
      hasDetails: false,
    },
  ],
};

const dexcom: Connection = {
  id: "connector:dexcom",
  kind: ConnectionKind.Connector,
  direction: ConnectionDirection.Fetches,
  status: ConnectionStatus.Error,
  name: "Dexcom",
  icon: "dexcom",
  connectorId: "dexcom",
  errorReason: ConnectorSyncReason.SignInFailed,
  lastSyncAt: minutesAgo(90),
  recordCounts: { Glucose: 12 },
  streams: [
    {
      key: "dexcom-connector",
      dataSource: "dexcom-connector",
      name: "Dexcom",
      recordCounts: { Glucose: 12 },
      totalRecords: 12,
      canDelete: true,
    },
  ],
  credentials: [],
};

const unnamedToken: Connection = {
  id: "token:1",
  kind: ConnectionKind.Token,
  direction: ConnectionDirection.NoRecords,
  status: ConnectionStatus.Quiet,
  streams: [],
  credentials: [
    {
      grantId: "grant-token",
      scopes: ["*"],
      createdAt: "2026-01-02T00:00:00Z",
      limitTo24Hours: true,
      isMigrated: true,
      hasDetails: true,
      canRevoke: true,
    },
  ],
};

const loop: Connection = {
  id: "app:loop",
  kind: ConnectionKind.App,
  direction: ConnectionDirection.Sends,
  status: ConnectionStatus.Stopped,
  name: "Loop",
  lastRecordAt: minutesAgo(600),
  totalRecords: 20,
  streams: [],
  credentials: [],
};

const newToken: Connection = {
  id: "token:new",
  kind: ConnectionKind.Token,
  direction: ConnectionDirection.NoRecords,
  status: ConnectionStatus.Waiting,
  name: "Home Assistant",
  streams: [],
  credentials: [
    {
      grantId: "grant-new",
      scopes: ["glucose.read"],
      createdAt: minutesAgo(1),
      hasDetails: true,
      canRevoke: true,
    },
  ],
};

function loaded(overview: ConnectionsOverview) {
  const answer = { windowDays: 30, activeWithinMinutes: 15, ...overview };
  mocks.connections.mockReturnValue(
    remoteQuery(() => answer, { refresh: mocks.refreshConnections })
  );
}

function asManager() {
  page.data.effectivePermissions = ["tenant.settings"];
  page.data.refusedAsDemoSubject = false;
}

beforeEach(() => {
  vi.clearAllMocks();
  mocks.syncProgress = {};
  asManager();
  page.data.isHandedOffSession = false;
  mocks.statuses.mockReturnValue([]);
  const overviewAnswer = {
    uploaderApps: [{ id: "xdrip", name: "xDrip+", icon: "xdrip" }],
    availableConnectors: [
      { id: "dexcom", name: "Dexcom", isConfigured: true },
      {
        id: "glooko",
        name: "Glooko",
        description: "Glooko cloud",
        documentationUrl: "https://docs.example/glooko",
      },
      { id: "googlehealth", name: "Google Health" },
    ],
    apiEndpoint: { baseUrl: "https://example.test" },
  };
  mocks.overview.mockReturnValue(
    remoteQuery(() => overviewAnswer, { refresh: mocks.refreshOverview })
  );
  mocks.googleHealth.mockReturnValue(
    remoteQuery(() => null, { refresh: mocks.refreshGoogleHealth })
  );
  loaded({ connections: [xdrip, dexcom, loop, newToken, unnamedToken] });
});

describe("connections page states", () => {
  it("shows neither a list nor an empty state while the connections load", async () => {
    mocks.connections.mockReturnValue(
      remoteQuery(() => undefined, { refresh: mocks.refreshConnections })
    );
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "Connectors & apps", level: 1 }))
      .toBeVisible();
    await expect
      .element(browserPage.getByText("No connections", { exact: true }))
      .not.toBeInTheDocument();
    await expect
      .element(browserPage.getByRole("button", { name: "Add a connection" }))
      .not.toBeInTheDocument();
  });

  it("reports a failed load once, with a retry", async () => {
    mocks.connections.mockReturnValue(
      remoteQuery(() => undefined, {
        error: () => new Error("boom"),
        refresh: mocks.refreshConnections,
      })
    );
    await render(ConnectorsPage);

    await expect.element(browserPage.getByRole("alert")).toBeVisible();
    await expect
      .element(browserPage.getByText("No connections", { exact: true }))
      .not.toBeInTheDocument();

    await browserPage.getByRole("button", { name: "Try again" }).click();
    expect(mocks.refreshConnections).toHaveBeenCalledTimes(1);
  });

  it("states that there are no connections and leads with the Nightscout move", async () => {
    page.data.effectivePermissions = ["*"];
    loaded({ connections: [] });
    await render(ConnectorsPage);

    await expect.element(browserPage.getByText("No connections", { exact: true })).toBeVisible();
    await expect
      .element(browserPage.getByRole("button", { name: "Add a connection" }))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: /Move from Nightscout/ }))
      .toBeVisible();
  });
});

describe("connections list", () => {
  it("lists active and error connections under a real heading", async () => {
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "Connections", level: 2 }))
      .toBeVisible();

    const xdripRow = browserPage.getByRole("button", { name: /xDrip\+/ });
    await expect.element(xdripRow).toBeVisible();
    await expect.element(xdripRow).toMatchTextContent("Sends to Nocturne");
    await expect.element(xdripRow).toMatchTextContent("Active");
    await expect.element(xdripRow).toMatchTextContent("8,640 records in the last 30 days");
    await expect.element(xdripRow).toMatchTextContent("Last record");

    const dexcomRow = browserPage.getByRole("button", { name: /Dexcom/ });
    await expect.element(dexcomRow).toMatchTextContent("Nocturne fetches");
    await expect.element(dexcomRow).toMatchTextContent("Error");
    await expect.element(dexcomRow).toMatchTextContent("Last sync");
    await expect
      .element(dexcomRow)
      .toMatchTextContent("Sign-in to the connector failed. Check the connector settings.");
  });

  it("keeps a stopped and a waiting connection in the main list, with their status", async () => {
    await render(ConnectorsPage);

    const stopped = browserPage.getByRole("button", { name: /Loop/ });
    await expect.element(stopped).toBeVisible();
    await expect.element(stopped).toMatchTextContent("Stopped");
    await expect.element(stopped).toMatchTextContent("Last record");

    const waiting = browserPage.getByRole("button", { name: /Home Assistant/ });
    await expect.element(waiting).toBeVisible();
    await expect.element(waiting).toMatchTextContent("Waiting for first use");
  });

  it("keeps connections that are not in use behind a disclosure that counts them", async () => {
    await render(ConnectorsPage);

    const disclosure = browserPage.getByRole("button", { name: "Not in use (1)" });
    await expect.element(disclosure).toBeVisible();
    await expect
      .element(browserPage.getByRole("button", { name: /API token/ }))
      .not.toBeInTheDocument();

    await disclosure.click();

    const tokenRow = browserPage.getByRole("button", { name: /API token/ });
    await expect.element(tokenRow).toBeVisible();
    await expect.element(tokenRow).toMatchTextContent("No records in the last 30 days");
    await expect.element(tokenRow).toMatchTextContent("Last used");
  });

  it("keeps a quiet connector in the list, since it still syncs", async () => {
    loaded({
      connections: [
        {
          id: "connector:glooko",
          kind: ConnectionKind.Connector,
          direction: ConnectionDirection.Fetches,
          status: ConnectionStatus.Quiet,
          name: "Glooko",
          connectorId: "glooko",
          streams: [],
          credentials: [],
        },
      ],
    });
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("button", { name: /Glooko/ }))
      .toMatchTextContent("Quiet");
    await expect.element(browserPage.getByText("Not in use")).not.toBeInTheDocument();
  });

  it("lists other sources only when there are some, collapsed", async () => {
    loaded({
      connections: [xdrip],
      otherSources: [
        {
          key: "mystery",
          name: "Mystery uploader",
          totalRecords: 12,
          canDelete: true,
        },
        {
          key: "shared",
          recordsKey: "source:shared",
          name: "Shared name",
          totalRecords: 7,
          canDelete: false,
        },
      ],
    });
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "Other sources", level: 2 }))
      .toBeVisible();
    const disclosure = browserPage.getByRole("button", { name: "2 sources" });
    await expect.element(disclosure).toBeVisible();
    await expect
      .element(browserPage.getByText("Records in the last 30 days that no connection wrote."))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("button", { name: /Mystery uploader/ }))
      .not.toBeInTheDocument();

    await disclosure.click();
    await expect
      .element(browserPage.getByText("A connection also sends records under this name."))
      .toBeVisible();
    await browserPage.getByRole("button", { name: /Shared name/ }).click();
    await expect
      .element(browserPage.getByRole("link", { name: "Latest records" }))
      .toHaveAttribute("href", "/settings/connectors/latest-records?source=source%3Ashared");
    await expect
      .element(browserPage.getByRole("button", { name: "Delete data..." }))
      .not.toBeInTheDocument();
    await browserPage.getByRole("button", { name: "Cancel" }).click();
    await browserPage.getByRole("button", { name: /Mystery uploader/ }).click();
    await expect.element(browserPage.getByRole("button", { name: "Delete data..." })).toBeVisible();
  });

  it("omits the other sources card when there are none", async () => {
    await render(ConnectorsPage);

    await expect.element(browserPage.getByRole("button", { name: /xDrip\+/ })).toBeVisible();
    await expect.element(browserPage.getByText(/Other sources/)).not.toBeInTheDocument();
  });
});

describe("connection detail", () => {
  it("tells with the server's threshold why a stopped connection has no recent record", async () => {
    loaded({ connections: [loop], activeWithinMinutes: 20 });
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Loop/ }).click();

    await expect
      .element(browserPage.getByRole("dialog").getByText(/last 20 minutes/))
      .toMatchTextContent("It is possible that it stopped");
  });

  it("tells that a quiet connection that sends treatments only is normal", async () => {
    loaded({
      connections: [{ ...loop, id: "app:pump", name: "Pump app", status: ConnectionStatus.Quiet }],
    });
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Not in use (1)" }).click();
    await browserPage.getByRole("button", { name: /Pump app/ }).click();

    await expect
      .element(browserPage.getByRole("dialog").getByText(/last 15 minutes/))
      .toMatchTextContent("This is normal");
  });

  it("shows streams and credentials, and revokes only the viewer's own grant", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /xDrip\+/ }).click();

    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByRole("heading", { name: "Access" })).toBeVisible();
    await expect
      .element(dialog.getByRole("heading", { name: "Records in the last 30 days" }))
      .toBeVisible();
    await expect.element(dialog.getByText("8,600").first()).toBeVisible();
    expect(dialog.getByRole("heading", { name: "Streams" }).elements()).toHaveLength(0);
    await expect.element(dialog.getByText("xDrip-DexcomG7")).not.toBeVisible();
    await dialog.getByRole("button", { name: "Records by device name" }).click();
    await expect.element(dialog.getByText("xDrip-DexcomG7")).toBeVisible();
    await expect.element(dialog.getByText("Pixel 9")).toBeVisible();
    await expect.element(dialog.getByText("Verified", { exact: true })).toBeVisible();
    await expect.element(dialog.getByText("Partner phone")).toBeVisible();
    await expect.element(dialog.getByText("Belongs to another member")).toBeVisible();
    expect(dialog.getByRole("button", { name: "Revoke" }).elements()).toHaveLength(1);
    expect(dialog.getByRole("button", { name: /permission/ }).elements()).toHaveLength(1);

    await dialog.getByRole("button", { name: "2 permissions" }).click();
    await expect
      .element(dialog.getByText("View, record and remove glucose readings"))
      .toBeVisible();

    await dialog.getByRole("button", { name: "Revoke" }).click();
    const confirm = browserPage.getByRole("alertdialog");
    await expect.element(confirm).toMatchTextContent("2 paired devices");
    await confirm.getByRole("button", { name: "Revoke" }).click();

    await expect.poll(() => mocks.revokeApp.mock.calls).toEqual([["grant-own"]]);
    expect(mocks.revokeToken).not.toHaveBeenCalled();
    // The command invalidates the connections itself.
    expect(mocks.refreshConnections).not.toHaveBeenCalled();
  });

  it("reads the wildcard scope as full access and revokes a token as a direct grant", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Not in use (1)" }).click();
    await browserPage.getByRole("button", { name: /API token/ }).click();

    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByText("Full access")).toBeVisible();
    expect(dialog.getByText(/No records in the last 30 days/).elements()).toHaveLength(1);
    await expect.element(dialog.getByText("24-hour limit")).toBeVisible();
    await expect.element(dialog.getByText("Legacy: rotate to per-device key")).toBeVisible();

    await dialog.getByRole("button", { name: "Revoke" }).click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Revoke" }).click();

    await expect.poll(() => mocks.revokeToken.mock.calls).toEqual([["grant-token"]]);
    expect(mocks.revokeApp).not.toHaveBeenCalled();
  });

  it("offers no delete on the stream of an app, whoever manages the site", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /xDrip\+/ }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: "Records by device name" }).click();
    await expect.element(dialog.getByText("xDrip-DexcomG7")).toBeVisible();
    expect(dialog.getByRole("button", { name: /Delete data/ }).elements()).toHaveLength(0);
  });

  it("offers no delete on the stream of a token", async () => {
    loaded({
      connections: [
        {
          ...newToken,
          direction: ConnectionDirection.Sends,
          status: ConnectionStatus.Active,
          recordCounts: { Glucose: 3 },
          streams: [
            {
              key: "ha",
              device: "home-assistant",
              name: "Home Assistant",
              recordCounts: { Glucose: 3 },
              totalRecords: 3,
              canDelete: false,
            },
          ],
        },
      ],
    });
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Home Assistant/ }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: "Records by device name" }).click();
    await expect.element(dialog.getByText("home-assistant")).toBeVisible();
    expect(dialog.getByRole("button", { name: /Delete data from/ }).elements()).toHaveLength(0);
  });

  it("offers delete on a connector stream, and returns to the connection on cancel", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();
    await browserPage
      .getByRole("dialog")
      .getByRole("button", { name: "Records by device name" })
      .click();
    await browserPage.getByRole("button", { name: "Delete data from Dexcom" }).click();
    await expect.element(browserPage.getByRole("button", { name: "Delete data..." })).toBeVisible();

    await browserPage.getByRole("button", { name: "Cancel" }).click();

    await expect
      .element(browserPage.getByRole("dialog").getByText("Nocturne fetches"))
      .toBeVisible();
  });

  it("shows only the label and the owner note for another member's credential", async () => {
    loaded({
      connections: [
        {
          ...xdrip,
          lastRecordAt: undefined,
          credentials: [
            {
              grantId: "grant-other",
              label: "Partner phone",
              scopes: [],
              createdAt: "2026-01-03T00:00:00Z",
              hasDetails: false,
            },
          ],
        },
      ],
    });
    await render(ConnectorsPage);

    const row = browserPage.getByRole("button", { name: /xDrip\+/ });
    await expect.element(row).toBeVisible();
    await expect.element(row).not.toMatchTextContent("Last used");
    await row.click();

    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByText("Partner phone")).toBeVisible();
    await expect.element(dialog.getByText("Belongs to another member")).toBeVisible();
    await expect.element(dialog).not.toMatchTextContent("Last used");
    await expect.element(dialog).not.toMatchTextContent("Never");
    expect(dialog.getByRole("button", { name: /permission/ }).elements()).toHaveLength(0);
    expect(dialog.getByRole("button", { name: "Revoke" }).elements()).toHaveLength(0);
  });

  it("lists an imported connector as imported, with no sync", async () => {
    const oura: Connection = {
      id: "connector:oura",
      kind: ConnectionKind.Connector,
      direction: ConnectionDirection.Imports,
      status: ConnectionStatus.Imported,
      name: "Oura",
      icon: "oura",
      connectorId: "oura",
      lastRecordAt: minutesAgo(6000),
      recordCounts: { HeartRate: 500 },
      streams: [],
      credentials: [],
    };
    loaded({ connections: [xdrip, oura] });
    await render(ConnectorsPage);

    const ouraRow = browserPage.getByRole("button", { name: /Oura/ });
    await expect.element(ouraRow).toMatchTextContent("Imported from a file");
    await expect.element(ouraRow).toMatchTextContent("Imported");
    await expect.element(ouraRow).not.toMatchTextContent("Off");
    await expect.element(ouraRow).not.toMatchTextContent("Last sync");

    await ouraRow.click();
    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByRole("link", { name: "Configure" })).toBeVisible();
    expect(dialog.getByRole("button", { name: "Sync now" }).elements()).toHaveLength(0);
  });

  it("offers a connector its configuration page and its sync", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();

    const dialog = browserPage.getByRole("dialog");
    await expect
      .element(dialog.getByRole("link", { name: "Configure" }))
      .toHaveAttribute("href", expect.stringContaining("settings/connectors/dexcom"));

    await dialog.getByRole("button", { name: "Sync now" }).click();
    await expect
      .poll(() => mocks.triggerSync.mock.calls)
      .toEqual([[{ id: "dexcom", request: {} }]]);
  });

  it("shows what the connector could not read in its row and its details", async () => {
    mocks.statuses.mockReturnValue([
      { id: "dexcom", name: "Dexcom", isEnabled: true, unread: { records: 2 } },
      { id: "libre", name: "Libre", isEnabled: true, unread: { doses: 1 } },
    ]);
    await render(ConnectorsPage);

    const row = browserPage.getByRole("button", { name: /Dexcom/ });
    await expect.element(row).toMatchTextContent("Nocturne could not read some records.");
    await row.click();
    await expect
      .element(browserPage.getByRole("dialog").getByTestId("unread-records"))
      .toMatchTextContent("2 records were not added");
  });

  it("shows only the connector whose sync the person started while another syncs", async () => {
    mocks.statuses.mockReturnValue([
      { id: "dexcom", name: "Dexcom", isEnabled: true },
      { id: "libre", name: "Libre", isEnabled: true },
    ]);
    mocks.syncProgress = {
      libre: {
        connectorId: "libre",
        connectorName: "Libre",
        phase: SyncPhase.Syncing,
        timestamp: new Date().toISOString(),
        messageType: "FetchingData",
        messageParams: null,
      },
    };
    let finish: (result: { success: boolean }) => void = () => {};
    mocks.triggerSync.mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      })
    );
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();
    await browserPage.getByRole("dialog").getByRole("button", { name: "Sync now" }).click();

    const lines = browserPage.getByRole("list", { name: "Sync progress" }).getByRole("listitem");
    await expect.element(lines).toHaveLength(1);
    await expect.element(lines.first()).toMatchTextContent("Dexcom");
    await expect.element(lines.first()).not.toMatchTextContent("Libre");
    finish({ success: true });
  });

  it("allows one manual sync at a time", async () => {
    const libre: Connection = {
      ...dexcom,
      id: "connector:libre",
      name: "Libre",
      connectorId: "libre",
      errorReason: undefined,
    };
    loaded({ connections: [dexcom, libre] });
    mocks.statuses.mockReturnValue([
      { id: "dexcom", name: "Dexcom", isEnabled: true },
      { id: "libre", name: "Libre", isEnabled: true },
    ]);
    let finish: (result: { success: boolean }) => void = () => {};
    mocks.triggerSync.mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      })
    );
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();
    await browserPage.getByRole("dialog").getByRole("button", { name: "Sync now" }).click();
    const lines = browserPage.getByRole("list", { name: "Sync progress" }).getByRole("listitem");
    await expect.element(lines).toHaveLength(1);
    await userEvent.keyboard("{Escape}");

    await browserPage.getByRole("button", { name: /Libre/ }).click();
    const syncNow = browserPage.getByRole("dialog").getByRole("button", { name: "Sync now" });
    await expect.element(syncNow).toBeDisabled();
    await expect
      .element(browserPage.getByText("Another sync is running. Wait for it to end."))
      .toBeVisible();

    finish({ success: true });
    await expect.element(syncNow).toBeEnabled();
    expect(mocks.triggerSync).toHaveBeenCalledTimes(1);
  });
});

describe("sync from the connector details", () => {
  const FALLBACK = "We could not start this sync. Try again.";

  beforeEach(() => {
    mocks.statuses.mockReturnValue([
      {
        id: "dexcom",
        name: "Dexcom",
        isEnabled: true,
        status: ConnectionStatus.Active,
      },
    ]);
  });

  async function openDetails() {
    await render(WithTooltipProvider, { props: { component: ConnectorsPage } });
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();
    await browserPage.getByRole("button", { name: "Connector details" }).click();
  }

  async function syncRange() {
    await openDetails();
    await browserPage.getByRole("button", { name: "Sync a date range" }).click();
  }

  it("runs a date-range sync as one line of the shared manual sync", async () => {
    let finish: (result: { success: boolean }) => void = () => {};
    mocks.triggerSync.mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      })
    );
    await syncRange();

    const lines = browserPage.getByRole("list", { name: "Sync progress" }).getByRole("listitem");
    await expect.element(lines).toHaveLength(1);
    await expect.element(lines.first()).toMatchTextContent("Dexcom");
    expect(mocks.triggerSync).toHaveBeenCalledTimes(1);
    const [{ id, request }] = mocks.triggerSync.mock.calls[0];
    expect(id).toBe("dexcom");
    expect(request.from).toEqual(expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/));
    expect(request.to).toEqual(expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/));
    finish({ success: true });
  });

  it("closes the connector details while the sync runs", async () => {
    let finish: (result: { success: boolean }) => void = () => {};
    mocks.triggerSync.mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      })
    );
    await syncRange();

    await expect
      .element(browserPage.getByRole("heading", { name: "Syncing connectors" }))
      .toBeVisible();
    await expect
      .element(browserPage.getByText("Connector health and data metrics"))
      .not.toBeInTheDocument();
    finish({ success: true });
  });

  it("reports the count the sync landed and refreshes the page", async () => {
    mocks.triggerSync.mockResolvedValueOnce({
      success: true,
      itemsSynced: { Glucose: 288 },
    });
    await syncRange();

    await expect.element(browserPage.getByText("288 items synced")).toBeVisible();
    expect(mocks.refreshStatuses).toHaveBeenCalled();
  });

  it.each([
    { success: false, stored: 288, refreshes: 1 },
    { success: false, stored: 0, refreshes: 0 },
    { success: true, stored: 0, refreshes: 1 },
  ])(
    "refreshes the page $refreshes times after a sync with success $success that stored $stored items",
    async ({ success, stored, refreshes }) => {
      mocks.triggerSync.mockResolvedValueOnce({
        success,
        reason: success ? undefined : ConnectorSyncReason.SyncCutShort,
        itemsSynced: { Glucose: stored },
      });
      await syncRange();

      await expect.element(browserPage.getByText(`${stored} items synced`)).toBeVisible();
      expect(mocks.refreshStatuses).toHaveBeenCalledTimes(refreshes);
    }
  );

  it("keeps a refresh the page could not finish out of the sync's result", async () => {
    const reported = vi.spyOn(toast, "error").mockImplementation(() => "");
    mocks.refreshStatuses.mockImplementationOnce(async () =>
      error(500, "npgsql: connection reset")
    );
    mocks.triggerSync.mockResolvedValueOnce({
      success: true,
      itemsSynced: { Glucose: 288 },
    });
    await syncRange();

    await expect.element(browserPage.getByText("288 items synced")).toBeVisible();
    expect(mocks.refreshStatuses).toHaveBeenCalledTimes(1);
    expect(reported).toHaveBeenCalledTimes(1);
    expect(String(reported.mock.calls[0][0])).not.toContain("npgsql");
    expect(browserPage.getByText(FALLBACK).elements()).toHaveLength(0);
    expect(browserPage.getByText("npgsql: connection reset").elements()).toHaveLength(0);
    reported.mockRestore();
  });

  it("disables the details dialog's sync while a scheduled run of its connector is in progress", async () => {
    mocks.syncProgress = {
      dexcom: {
        connectorId: "dexcom",
        connectorName: "Dexcom",
        phase: SyncPhase.Syncing,
        timestamp: new Date().toISOString(),
        messageType: "FetchingData",
        messageParams: null,
      },
    };
    await openDetails();

    await expect
      .element(browserPage.getByRole("button", { name: "Sync a date range" }))
      .toBeDisabled();
    expect(mocks.triggerSync).not.toHaveBeenCalled();
  });

  it("shows the server's reason when the sync was refused", async () => {
    mocks.triggerSync.mockImplementationOnce(async () =>
      error(409, "A sync for this connector is already running.")
    );
    await syncRange();

    await expect
      .element(browserPage.getByText("A sync for this connector is already running."))
      .toBeVisible();
  });

  it("translates the reason of a result the server returned", async () => {
    mocks.triggerSync.mockResolvedValueOnce({
      success: false,
      reason: ConnectorSyncReason.SignInFailed,
      message: "raw vendor text",
    });
    await syncRange();

    await expect
      .element(
        browserPage
          .getByRole("dialog")
          .getByText("Sign-in to the connector failed. Check the connector settings.")
      )
      .toBeVisible();
    expect(browserPage.getByText("raw vendor text").elements()).toHaveLength(0);
    expect(browserPage.getByText(FALLBACK).elements()).toHaveLength(0);
  });

  it("keeps a server fault behind the page's own wording", async () => {
    mocks.triggerSync.mockImplementationOnce(async () => error(500, "npgsql: connection reset"));
    await syncRange();

    await expect.element(browserPage.getByText(FALLBACK)).toBeVisible();
    expect(browserPage.getByText("npgsql: connection reset").elements()).toHaveLength(0);
  });

  /**
   * The generated client's own rejection is an `Error`, so rendering a caught `message` reads as
   * safe and is not: it is boilerplate the client wrote, and a body it could not parse arrives as a
   * `SyntaxError` quoting the body.
   */
  it("keeps the generated client's own error text out of the result", async () => {
    mocks.triggerSync.mockImplementationOnce(async () => {
      throw new ApiException(
        "An unexpected server error occurred.",
        500,
        "<html><body>502 Bad Gateway</body></html>",
        {},
        null
      );
    });
    await syncRange();

    await expect.element(browserPage.getByText(FALLBACK)).toBeVisible();
    expect(browserPage.getByText("An unexpected server error occurred.").elements()).toHaveLength(
      0
    );
    expect(browserPage.getByText("502 Bad Gateway", { exact: false }).elements()).toHaveLength(0);
  });

  it("keeps an unparsable response body out of the result", async () => {
    mocks.triggerSync.mockImplementationOnce(async () => {
      JSON.parse("<html><body>502 Bad Gateway</body></html>");
      throw new Error("unreachable");
    });
    await syncRange();

    await expect.element(browserPage.getByText(FALLBACK)).toBeVisible();
    expect(browserPage.getByText("502 Bad Gateway", { exact: false }).elements()).toHaveLength(0);
  });

  it("disables the details dialog's sync while another manual sync runs", async () => {
    const libre: Connection = {
      ...dexcom,
      id: "connector:libre",
      name: "Libre",
      connectorId: "libre",
      errorReason: undefined,
    };
    loaded({ connections: [dexcom, libre] });
    mocks.statuses.mockReturnValue([
      {
        id: "dexcom",
        name: "Dexcom",
        isEnabled: true,
        status: ConnectionStatus.Active,
      },
      {
        id: "libre",
        name: "Libre",
        isEnabled: true,
        status: ConnectionStatus.Active,
      },
    ]);
    let finish: (result: { success: boolean }) => void = () => {};
    mocks.triggerSync.mockReturnValueOnce(
      new Promise((resolve) => {
        finish = resolve;
      })
    );
    await render(WithTooltipProvider, { props: { component: ConnectorsPage } });
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();
    await browserPage.getByRole("dialog").getByRole("button", { name: "Sync now" }).click();
    await userEvent.keyboard("{Escape}");

    await browserPage.getByRole("button", { name: /Libre/ }).click();
    await browserPage.getByRole("button", { name: "Connector details" }).click();
    const syncRangeButton = browserPage
      .getByRole("dialog")
      .getByRole("button", { name: "Sync a date range" });
    await expect.element(syncRangeButton).toBeDisabled();

    finish({ success: true });
    await expect.element(syncRangeButton).toBeEnabled();
    expect(mocks.triggerSync).toHaveBeenCalledTimes(1);
  });
});

describe("sync all connectors", () => {
  it("sends an empty request to each enabled connector, so each resumes from its own point", async () => {
    mocks.statuses.mockReturnValue([
      { id: "dexcom", name: "Dexcom", isEnabled: true },
      { id: "libre", name: "Libre", isEnabled: true },
      { id: "glooko", name: "Glooko", isEnabled: false },
    ]);
    await render(ConnectorsPage);

    await browserPage.getByRole("button", { name: "Sync all connectors" }).click();

    await expect.poll(() => mocks.triggerSync.mock.calls).toHaveLength(2);
    expect(mocks.triggerSync.mock.calls).toEqual([
      [{ id: "dexcom", request: {} }],
      [{ id: "libre", request: {} }],
    ]);
    for (const [{ request }] of mocks.triggerSync.mock.calls) {
      expect(Object.keys(request)).toEqual([]);
    }
  });
});

describe("member who cannot manage connectors", () => {
  beforeEach(() => {
    page.data.effectivePermissions = ["glucose.read"];
  });

  it("keeps the rights over their own credentials and loses the connector actions", async () => {
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("button", { name: "Add a connection" }))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("button", { name: "Sync all connectors" }))
      .not.toBeInTheDocument();

    await browserPage.getByRole("button", { name: /xDrip\+/ }).click();
    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByText("Pixel 9")).toBeVisible();
    expect(dialog.getByRole("button", { name: "Revoke" }).elements()).toHaveLength(1);
    expect(dialog.getByRole("button", { name: /Delete data/ }).elements()).toHaveLength(0);
  });

  it("offers a connector no configuration and no sync", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();

    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByText("Nocturne fetches")).toBeVisible();
    expect(dialog.getByRole("link", { name: "Configure" }).elements()).toHaveLength(0);
    expect(dialog.getByRole("button", { name: "Sync now" }).elements()).toHaveLength(0);
  });

  it("adds an app or a token, and is not offered a cloud account", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: /xDrip\+/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /Create API token/ })).toBeVisible();
    await expect.element(dialog.getByRole("link", { name: /Enter a device code/ })).toBeVisible();
    expect(dialog.getByRole("button", { name: /A cloud account/ }).elements()).toHaveLength(0);
    expect(dialog.getByRole("button", { name: "Back" }).elements()).toHaveLength(0);
  });
});

describe("add a connection", () => {
  it("lists uploader apps and the manual setup in the app branch", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: /An app on your phone or computer/ }).click();

    await expect.element(dialog.getByRole("button", { name: /xDrip\+/ })).toBeVisible();
    await expect.element(dialog.getByRole("heading", { name: "Set up manually" })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /Create API token/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: "Copy base URL" })).toBeVisible();

    await dialog.getByRole("searchbox", { name: "Search apps" }).fill("zzz");
    await expect.element(dialog.getByText("No apps match.")).toBeVisible();
  });

  it("lists only connectors with no configuration in the cloud branch", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: /A cloud account/ }).click();

    await expect
      .element(dialog.getByRole("link", { name: /Glooko cloud/ }))
      .toHaveAttribute("href", expect.stringContaining("settings/connectors/glooko"));
    await expect
      .element(dialog.getByRole("link", { name: "Glooko documentation" }))
      .toHaveAttribute("href", "https://docs.example/glooko");
    await expect.element(dialog.getByRole("link", { name: /Dexcom/ })).not.toBeInTheDocument();
  });

  it("moves focus to the row of a token it created", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();
    await browserPage
      .getByRole("dialog")
      .getByRole("button", { name: /An app on your phone or computer/ })
      .click();
    await browserPage
      .getByRole("dialog")
      .getByRole("button", { name: /Create API token/ })
      .click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Label" }).fill("Home Assistant");
    await dialog.getByRole("button", { name: "Create token" }).click();
    await expect
      .element(dialog.getByRole("textbox", { name: "Base URL" }))
      .toHaveValue("https://example.test");
    await dialog.getByRole("button", { name: "Done" }).click();

    await expect.element(browserPage.getByRole("button", { name: /Home Assistant/ })).toHaveFocus();
  });

  it("shows an unavailable Google Health as a reason, not a link", async () => {
    mocks.googleHealth.mockReturnValue(
      remoteQuery(() => ({ available: false, configured: false, connected: false }), {
        refresh: mocks.refreshGoogleHealth,
      })
    );
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: /A cloud account/ }).click();

    await expect.element(dialog.getByText("Not enabled on this Nocturne server")).toBeVisible();
    expect(dialog.getByRole("link", { name: /Google Health/ }).elements()).toHaveLength(0);
  });

  it.each([
    { loading: true, error: undefined, label: "Loading..." },
    {
      loading: false,
      error: new Error("status failed"),
      label: "Status unavailable",
    },
    { loading: false, error: undefined, label: "Not connected" },
  ])("offers Google Health with its status as $label", async ({ loading, error, label }) => {
    mocks.googleHealth.mockReturnValue(
      remoteQuery(() => undefined, {
        loading: () => loading,
        error: () => error,
        refresh: mocks.refreshGoogleHealth,
      })
    );
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: /A cloud account/ }).click();

    await expect
      .element(
        dialog.getByRole("link", { name: /Google Health/ }).getByText(label, { exact: true })
      )
      .toBeVisible();
  });
});

describe("Google Health status", () => {
  it("lists a configured Google Health import with the connections", async () => {
    mocks.googleHealth.mockReturnValue(
      remoteQuery(
        () => ({
          available: true,
          connectionState: GoogleHealthConnectionState.Active,
          configured: true,
          connected: true,
        }),
        { refresh: mocks.refreshGoogleHealth }
      )
    );
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("link", { name: /Google Health/ }))
      .toMatchTextContent("Waiting for the first successful sync");
  });

  it("keeps a disconnected Google Health import listed, with its next step", async () => {
    mocks.googleHealth.mockReturnValue(
      remoteQuery(
        () => ({
          available: true,
          connectionState: GoogleHealthConnectionState.Disconnected,
          configured: true,
          connected: false,
        }),
        { refresh: mocks.refreshGoogleHealth }
      )
    );
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("link", { name: /Google Health/ }))
      .toMatchTextContent("Reconnect to resume importing");
  });

  it.each([
    { permissions: ["glucose.read"], demo: false, allowed: false },
    { permissions: ["tenant.settings"], demo: true, allowed: false },
    { permissions: ["*"], demo: true, allowed: false },
    { permissions: ["tenant.settings"], demo: false, allowed: true },
    { permissions: ["*"], demo: false, allowed: true },
  ])(
    "gates status query and refresh for $permissions (demo=$demo)",
    async ({ permissions, demo, allowed }) => {
      page.data.effectivePermissions = permissions;
      page.data.refusedAsDemoSubject = demo;
      await render(ConnectorsPage);

      await expect.element(browserPage.getByRole("button", { name: /xDrip\+/ })).toBeVisible();
      expect(mocks.googleHealth).toHaveBeenCalledTimes(allowed ? 1 : 0);
      await browserPage.getByRole("button", { name: "Refresh", exact: true }).click();
      expect(mocks.refreshGoogleHealth).toHaveBeenCalledTimes(allowed ? 1 : 0);
      expect(mocks.refreshConnections).toHaveBeenCalledTimes(1);
    }
  );
});

describe("caretaker, who sets up data sources but cannot manage settings", () => {
  beforeEach(() => {
    page.data.effectivePermissions = [
      "glucose.read",
      "treatments.readwrite",
      "connectors.readwrite",
    ];
  });

  it("syncs every connector and opens a connector's configuration and sync", async () => {
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("button", { name: "Sync all connectors" }))
      .toBeVisible();
    await browserPage.getByRole("button", { name: /Dexcom/ }).click();
    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByRole("link", { name: "Configure" })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: "Sync now" })).toBeVisible();
  });

  it("is offered a cloud account but not Google Health, which needs the site's settings", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: /A cloud account/ })).toBeVisible();
    expect(mocks.googleHealth).toHaveBeenCalledTimes(0);
  });
});

/**
 * A session opened from a sign-in link someone else issued is refused the connections list, a token
 * and a device approval, and nothing else on this page. Only those give way to the sign-in.
 */
describe("a session opened from a sign-in link", () => {
  beforeEach(() => {
    page.data.isHandedOffSession = true;
  });

  it("offers the sign-in in place of the list, and does not ask for it", async () => {
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByText("Sign in again to see your connections", { exact: false }))
      .toBeVisible();
    await expect.element(browserPage.getByText("xDrip+")).not.toBeInTheDocument();
    expect(mocks.connections).not.toHaveBeenCalled();
  });

  it("places the Nightscout move below the sign-in, since the connections were not read", async () => {
    page.data.effectivePermissions = ["*"];
    await render(ConnectorsPage);

    const move = browserPage.getByRole("link", { name: /Move from Nightscout/ });
    await expect.element(move).toBeVisible();
    expect(move.elements()).toHaveLength(1);
    const gate = browserPage.getByTestId("sign-in-gate").element();
    expect(
      gate.compareDocumentPosition(move.element()) & Node.DOCUMENT_POSITION_FOLLOWING
    ).toBeTruthy();
  });

  it("still adds a cloud account", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: /A cloud account/ }).click();

    await expect
      .element(dialog.getByRole("link", { name: /Glooko cloud/ }))
      .toHaveAttribute("href", expect.stringContaining("settings/connectors/glooko"));
  });

  it("offers the sign-in in place of the apps and the token, and keeps the base URL", async () => {
    await render(ConnectorsPage);
    await browserPage.getByRole("button", { name: "Add a connection" }).click();

    const dialog = browserPage.getByRole("dialog");
    await dialog.getByRole("button", { name: /An app on your phone or computer/ }).click();

    await expect
      .element(dialog.getByText("Sign in again to connect an app or create an API token."))
      .toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /xDrip\+/ })).not.toBeInTheDocument();
    await expect
      .element(dialog.getByRole("button", { name: /Create API token/ }))
      .not.toBeInTheDocument();
    await expect
      .element(dialog.getByRole("link", { name: /Enter a device code/ }))
      .not.toBeInTheDocument();
    await expect.element(dialog.getByRole("button", { name: "Copy base URL" })).toBeVisible();
  });
});

/** The names in the query of the address that the browser shows. */
const shownParams = () => [...(page.shallow?.url ?? page.url).searchParams.keys()];

/** Makes the page of the router reactive, as the real one is, until the test ends. */
function livePage(data: Record<string, unknown>) {
  const names = ["url", "shallow", "data"] as const;
  const before = Object.getOwnPropertyDescriptors(page);
  const live = reactiveFields({ url: page.url, shallow: null as unknown, data });
  for (const name of names) {
    Object.defineProperty(page, name, {
      get: () => live[name],
      set: (value) => {
        Object.assign(live, { [name]: value });
      },
      configurable: true,
      enumerable: true,
    });
  }
  onTestFinished(() => {
    for (const name of names) {
      Reflect.deleteProperty(page, name);
      if (before[name]) Object.defineProperty(page, name, before[name]);
    }
  });
}

/** What a reload of the page data does: a new page.url from the address of the navigation. */
function reloadData() {
  Object.assign(page, { url: new URL(page.url.href) });
}

describe("a link that names an app", () => {
  afterEach(() => {
    page.shallow = null;
    page.url = new URL("http://localhost/settings/connectors");
  });

  it("opens that app's setup and drops the parameter", async () => {
    page.url = new URL("http://localhost/settings/connectors?connect=xdrip");
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("dialog", { name: "Configure xDrip+" }))
      .toBeVisible();
    expect(shownParams()).toEqual([]);
  });

  it("opens Add a connection for an app it does not know", async () => {
    page.url = new URL("http://localhost/settings/connectors?connect=nonesuch");
    await render(ConnectorsPage);

    await expect
      .element(browserPage.getByRole("dialog", { name: "Add a connection" }))
      .toBeVisible();
    expect(shownParams()).toEqual([]);
  });
});

describe.each([
  ["connect=xdrip", "Configure xDrip+"],
  ["create-token=loopfollow", "Create API token"],
])("the link with %s", (query, name) => {
  afterEach(() => {
    page.shallow = null;
    page.url = new URL("http://localhost/settings/connectors");
  });

  it("does not open its dialog again when the page loads its data again", async () => {
    mocks.delegableScopes = ["*"];
    page.url = new URL(`http://localhost/settings/connectors?${query}`);
    livePage(page.data);
    await render(ConnectorsPage);
    const dialog = browserPage.getByRole("dialog", { name });
    await expect.element(dialog).toBeVisible();
    await userEvent.keyboard("{Escape}");
    await expect.element(dialog).not.toBeInTheDocument();

    reloadData();
    await tick();
    await expect.element(dialog).not.toBeInTheDocument();
  });
});

describe("a link that names an app for a token", () => {
  const HEALTH = ["health.read", "health.readwrite", "glucose.read", "glucose.readwrite"];
  const box = () => browserPage.getByRole("dialog", { name: "Create API token" });
  const level = (row: string) => box().getByRole("button", { name: row, exact: true });
  const create = () => box().getByRole("button", { name: "Create token" });

  /** The server lists each scope that an owner may give, and not only the one that covers all. */
  const OWNER = [...HEALTH, ...TOKEN_APPS.loopfollow.scopes, "*"];

  async function follow(query: string, delegable = OWNER) {
    mocks.delegableScopes = delegable;
    page.url = new URL(`http://localhost/settings/connectors?${query}`);
    await render(ConnectorsPage);
  }

  beforeEach(() => {
    mocks.createToken.mockClear();
  });

  afterEach(() => {
    page.shallow = null;
    mocks.delegableScopes = ["health.read", "health.readwrite"];
    page.url = new URL("http://localhost/settings/connectors");
    page.data.isHandedOffSession = false;
    confirmIdentity.settle(false);
  });

  it("opens the box with the label and the access of the app, and drops the parameter", async () => {
    await follow("create-token=sugarmate");

    await expect.element(box().getByLabelText("Label")).toHaveValue("Sugarmate");
    await expect.element(level("Blood glucose")).toHaveTextContent("Read");
    await expect.element(level("Blood glucose")).not.toHaveTextContent("write");
    await expect.element(level("All health data")).toHaveTextContent("No access");
    await expect.element(level("All permissions")).toHaveTextContent("No access");
    expect(shownParams()).toEqual([]);
  });

  it("creates nothing until the person selects Create, and then only what the box shows", async () => {
    await follow("create-token=loopfollow");

    for (const row of ["Blood glucose", "Treatments", "Device status", "Therapy settings"]) {
      await expect.element(level(row)).toHaveTextContent("Read");
      await expect.element(level(row)).not.toHaveTextContent("write");
    }
    for (const row of ["All health data", "All permissions"])
      await expect.element(level(row)).toHaveTextContent("No access");
    await expect.element(create()).toBeEnabled();
    expect(mocks.createToken).not.toHaveBeenCalled();

    await create().click();
    expect(mocks.createToken).toHaveBeenCalledExactlyOnceWith({
      label: "LoopFollow",
      scopes: ["glucose.read", "treatments.read", "devices.read", "therapy.read"],
      limitTo24Hours: false,
    });
  });

  it("lets the person change the access before the token is made", async () => {
    await follow("create-token=sugarmate");

    await level("Blood glucose").click();
    await browserPage.getByRole("option", { name: "Read & write" }).click();
    await box().getByLabelText("Label").fill("My clock");
    await create().click();

    expect(mocks.createToken).toHaveBeenCalledExactlyOnceWith({
      label: "My clock",
      scopes: ["glucose.read", "glucose.readwrite"],
      limitTo24Hours: false,
    });
  });

  it("ignores access, a label and an address in the link", async () => {
    await follow(
      "create-token=sugarmate&scopes=*&scope=health.readwrite&permissions=*&label=Evil&name=Evil&baseUrl=https://evil.example.com&url=https://evil.example.com"
    );

    await expect.element(create()).toBeEnabled();
    await create().click();

    expect(mocks.createToken).toHaveBeenCalledExactlyOnceWith({
      label: TOKEN_APPS.sugarmate.label,
      scopes: [...TOKEN_APPS.sugarmate.scopes],
      limitTo24Hours: false,
    });
    await expect.element(browserPage.getByRole("dialog", { name: "Token created" })).toBeVisible();
    for (const input of browserPage.getByRole("textbox").elements()) {
      expect((input as HTMLInputElement).value).not.toContain("evil");
    }
  });

  it.each(["nonesuch", "", "toString", "__proto__", "health.readwrite", "Sugarmate"])(
    "opens the box without a choice for the unknown id %j",
    async (id) => {
      await follow(`create-token=${id}`);

      await expect.element(box().getByLabelText("Label")).toHaveValue("");
      await expect.element(level("Blood glucose")).toHaveTextContent("No access");
      await expect.element(level("All health data")).toHaveTextContent("No access");
      await expect.element(level("All permissions")).toHaveTextContent("No access");
      await expect.element(create()).toBeDisabled();
      expect(shownParams()).toEqual([]);
    }
  );

  it("does not give a person access that is not their own", async () => {
    await follow("create-token=loopfollow", HEALTH);

    await expect
      .element(box().getByText("Some permissions are above your own access.", { exact: false }))
      .toBeVisible();
    await expect.element(create()).toBeDisabled();
  });

  it("asks a session from a sign-in link to sign in, and opens the box only after that", async () => {
    page.url = new URL("http://localhost/settings/connectors?create-token=sugarmate");
    livePage({ ...page.data, isHandedOffSession: true });
    await render(ConnectorsPage);

    await vi.waitFor(() => expect(confirmIdentity.open).toBe(true));
    await expect.element(box()).not.toBeInTheDocument();
    expect(shownParams()).toEqual(["create-token"]);

    // The sign-in loads the page data again before it closes its prompt.
    page.data = { ...page.data, isHandedOffSession: false };
    reloadData();
    await tick();
    await expect.element(box()).not.toBeInTheDocument();
    confirmIdentity.settle(true);
    await expect.element(box().getByLabelText("Label")).toHaveValue("Sugarmate");
    expect(shownParams()).toEqual([]);
  });

  it("asks one time only, and opens nothing when the person does not sign in", async () => {
    page.url = new URL("http://localhost/settings/connectors?create-token=sugarmate");
    livePage({ ...page.data, isHandedOffSession: true });
    await render(ConnectorsPage);
    await vi.waitFor(() => expect(confirmIdentity.open).toBe(true));

    confirmIdentity.settle(false);
    reloadData();
    await tick();
    expect(confirmIdentity.open).toBe(false);
    await expect.element(browserPage.getByRole("dialog")).not.toBeInTheDocument();
    expect(mocks.createToken).not.toHaveBeenCalled();
  });

  it("gives a demo visitor the same box as the button, and shows the refusal of the server", async () => {
    page.data.refusedAsDemoSubject = true;
    onTestFinished(() => {
      delete page.data.refusedAsDemoSubject;
    });
    mocks.createToken.mockRejectedValueOnce(new Error("refused"));
    await follow("create-token=sugarmate");

    await create().click();
    await expect.element(box().getByRole("alert")).toBeVisible();
    await expect.element(box().getByLabelText("API token")).not.toBeInTheDocument();
  });

  it("opens one box for a link that also names an app to set up", async () => {
    await follow("connect=xdrip&create-token=sugarmate");

    await expect.element(box().getByLabelText("Label")).toHaveValue("Sugarmate");
    expect(browserPage.getByRole("dialog").elements()).toHaveLength(1);
    expect(shownParams()).toEqual([]);
  });

  it("survives the return address of the sign-in", async () => {
    const link = "/settings/connectors?create-token=sugarmate";
    const back = new URL(signInAddress(link), "http://localhost").searchParams.get("returnUrl");
    expect(safeReturnUrl(back)).toBe(link);

    await follow(safeReturnUrl(back).split("?")[1]);
    await expect.element(box().getByLabelText("Label")).toHaveValue("Sugarmate");
  });

  it.each(["create-token=sugarmate", "create-token=nonesuch"])(
    "hands focus to Add a connection when the person closes the box of %s",
    async (query) => {
      await follow(query);
      await expect.element(create()).toBeVisible();

      await userEvent.keyboard("{Escape}");

      await expect.element(box()).not.toBeInTheDocument();
      await expect
        .element(browserPage.getByRole("button", { name: "Add a connection" }).first())
        .toHaveFocus();
    }
  );

  it("leaves the button on the page as it was", async () => {
    await follow("create-token=sugarmate");
    await expect.element(box().getByLabelText("Label")).toHaveValue("Sugarmate");
    await box().getByRole("button", { name: "Cancel" }).click();

    await browserPage.getByRole("button", { name: "Add a connection" }).first().click();
    const add = browserPage.getByRole("dialog", { name: "Add a connection" });
    const app = add.getByRole("button", { name: /An app on your phone or computer/ });
    if (app.elements().length > 0) await app.click();
    await add.getByRole("button", { name: /Create API token/ }).click();

    await expect.element(box().getByLabelText("Label")).toHaveValue("");
    await expect.element(level("All health data")).toHaveTextContent("Read & write");
  });
});
