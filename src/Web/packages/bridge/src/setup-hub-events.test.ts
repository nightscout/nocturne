import { createHash } from "node:crypto";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createServer, type Server } from "http";
import type { AddressInfo } from "node:net";
import type { ManagerOptions, Socket as ClientSocket, SocketOptions } from "socket.io-client";
import { signHandshakeTicket, signOverviewTicket } from "./lib/handshake-ticket.js";
import { connectClient, socketConnected, socketEvent } from "./test-stubs/socket-events.js";
import type { BridgeInstance } from "./types.js";

const hubs = vi.hoisted(() => {
  class FakeHub {
    state = "Disconnected";
    readonly invoked: unknown[][] = [];
    private readonly handlers = new Map<string, (...args: unknown[]) => void>();
    constructor(
      readonly name: string,
      readonly headers: Record<string, string>
    ) {}
    start = async () => {
      this.state = "Connected";
    };
    stop = async () => {
      this.state = "Disconnected";
    };
    invoke = async (...call: unknown[]) => {
      this.invoked.push(call);
      if (call[0] === "OverlayAlarms")
        return { cleared: hubs.overlayCleared, sounding: hubs.overlaySounding };
      return call[0] === "CurrentAlarm" ? hubs.sounding : { success: true, collections: [] };
    };
    private closed?: () => void;
    onclose(handler: () => void) {
      this.closed = handler;
    }
    /** The connection being lost. */
    close() {
      this.state = "Disconnected";
      this.closed?.();
    }
    onreconnecting() {}
    onreconnected() {}
    on(event: string, handler: (...args: unknown[]) => void) {
      this.handlers.set(event, handler);
    }
    /**
     * The API sending `event` on this hub. An event the bridge does not listen to is lost, as with
     * SignalR.
     */
    send(event: string, ...args: unknown[]) {
      this.handlers.get(event)?.(...args);
    }
  }
  const built: Record<string, FakeHub> = {};
  const hubs = {
    FakeHub,
    built,
    sounding: null as unknown,
    overlayCleared: false,
    overlaySounding: [] as unknown[],
  };
  return hubs;
});

vi.mock("@microsoft/signalr", () => {
  class HubConnectionBuilder {
    private hub?: InstanceType<typeof hubs.FakeHub>;
    withUrl(url: string, options: { headers?: Record<string, string> }) {
      const name = url.slice(url.lastIndexOf("/") + 1);
      this.hub = new hubs.FakeHub(name, options.headers ?? {});
      return this;
    }
    configureLogging() {
      return this;
    }
    build() {
      hubs.built[this.hub!.name] = this.hub!;
      return this.hub;
    }
  }
  return { HubConnectionBuilder, LogLevel: { Information: 1 } };
});

import { setupBridge } from "./setup.js";

const SECRET = "test-instance-key-0123456789";
const HOST = "rhys.nocturne.run";
const TENANT_ID = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1b";
const SUBJECT = "0a5f2c1e-1111-4222-8333-444455556666";
const CATEGORIES = ["entries", "treatments", "care"];
const KINDS = ["general", "alerts"];

/**
 * Answers every call the bridge makes to the API: the tenant list, the apex, and each credential's
 * admission.
 */
function stubApi() {
  const answers: Record<string, unknown> = {
    "/api/v4/admin/tenants": [{ id: TENANT_ID, slug: "rhys", isActive: true }],
    "/api/v4/status": { tenantSlug: null },
    "/api/v4/me/realtime-admission": {
      tenantRelay: true,
      categories: CATEGORIES,
      trackers: true,
      connectors: true,
      notificationKinds: KINDS,
      historyClamped: false,
      subjectId: SUBJECT,
      mayAck: true,
    },
  };
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: string | URL) => {
      const body = answers[new URL(String(input)).pathname] ?? {};
      return {
        ok: true,
        status: 200,
        statusText: "OK",
        headers: new Headers(),
        json: async () => body,
      };
    })
  );
}

describe("what the clients of a tenant hear of the events its hubs send", () => {
  let http: Server;
  let bridge: BridgeInstance;
  let port: number;
  const clients: ClientSocket[] = [];

  beforeEach(async () => {
    stubApi();
    hubs.sounding = null;
    http = createServer();
    bridge = await setupBridge(http, {
      signalr: {
        hubUrl: "http://api.internal/hubs/data",
        alarmHubUrl: "http://api.internal/hubs/alarm",
        configHubUrl: "http://api.internal/hubs/config",
        reconnectDelay: 10,
      },
      instanceKey: SECRET,
      baseDomain: "nocturne.run",
      tenantRefreshIntervalMs: 10,
    });
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    port = (http.address() as AddressInfo).port;
    await vi.waitFor(() => expect(bridge.isConnected()).toBe(true));
  });

  afterEach(async () => {
    for (const client of clients.splice(0)) client.disconnect();
    await bridge.disconnect();
    http.close();
    for (const name of Object.keys(hubs.built)) delete hubs.built[name];
    hubs.overlayCleared = false;
    hubs.overlaySounding = [];
    vi.unstubAllGlobals();
  });

  function open(namespace: string, options: Partial<ManagerOptions & SocketOptions> = {}) {
    const client = connectClient(`http://127.0.0.1:${port}${namespace}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": HOST },
      ...options,
    });
    clients.push(client);
    return client;
  }

  /** One client of each kind, past its admission. */
  async function everyClient() {
    const grant = {
      tenantRelay: true,
      categories: CATEGORIES,
      trackers: true,
      connectors: true,
      notificationKinds: KINDS,
      historyClamped: false,
      mayAck: false,
      subjectId: SUBJECT,
    };
    const web = open("/", { auth: { token: signHandshakeTicket(SECRET, HOST, TENANT_ID, grant) } });
    await socketEvent(web, "connect_ack");
    const storage = open("/storage");
    await socketConnected(storage);
    await storage.emitWithAck("subscribe", {
      accessToken: "aaps",
      collections: ["entries", "treatments"],
    });
    const alarm = open("/alarm");
    await socketConnected(alarm);
    await alarm.emitWithAck("subscribe", { accessToken: "aaps" });
    const overview = open("/overview", {
      auth: {
        token: signOverviewTicket(SECRET, HOST, { subjectId: SUBJECT, tenantIds: [TENANT_ID] }),
      },
    });
    await socketConnected(overview);
    return { web, storage, alarm, overview };
  }

  /** What each client hears of `send`, in the order it arrives. */
  async function heardOf(send: () => void) {
    const all = Object.entries(await everyClient());
    const heard: Record<string, [string, unknown][]> = {};
    const settled = all.map(
      ([name, client]) =>
        new Promise<void>((resolve) => {
          client.onAny((event: string, payload: unknown) => {
            if (event === "settled") resolve();
            else (heard[name] ??= []).push([event, payload]);
          });
        })
    );
    send();
    for (const namespace of ["/", "/storage", "/alarm", "/overview"])
      bridge.io.of(namespace).emit("settled");
    await Promise.all(settled);
    return heard;
  }

  const ping: [string, unknown][] = [["overviewUpdate", { tenantId: TENANT_ID }]];
  const carrying = (payload: object) => expect.objectContaining(payload);

  it("sends new readings to the web app as dataUpdate, with the fields the API sent", async () => {
    const reading = { _id: "e1", sgv: 120, date: 1000, type: "sgv" };

    expect(await heardOf(() => hubs.built.data.send("dataUpdate", [reading]))).toEqual({
      web: [["dataUpdate", [carrying(reading)]]],
      overview: ping,
    });
  });

  it.each(["create", "update", "delete"])(
    "sends a storage %s to the web app and to v3 storage clients",
    async (event) => {
      const change = { colName: "treatments", identifier: "t1", doc: { _id: "t1", insulin: 2 } };

      expect(await heardOf(() => hubs.built.data.send(event, change))).toEqual({
        web: [[event, change]],
        storage: [[event, change]],
        overview: ping,
      });
    }
  );

  it.each(["create", "update", "delete"])(
    "sends no overview ping for the %s of a record the overview does not show",
    async (event) => {
      expect(
        await heardOf(() =>
          hubs.built.data.send(event, { colName: "settings", doc: { _id: "s1" } })
        )
      ).toEqual({});
    }
  );

  it.each(["notificationCreated", "notificationArchived", "notificationUpdated"])(
    "sends %s to the web app of the member it names, when it reads that kind",
    async (event) => {
      expect(
        await heardOf(() => hubs.built.data.send(event, { id: "n1" }, "another-member", "general"))
      ).toEqual({});
      expect(
        await heardOf(() => hubs.built.data.send(event, { id: "n1" }, SUBJECT, "glucose"))
      ).toEqual({});
      expect(
        await heardOf(() => hubs.built.data.send(event, { id: "n1" }, SUBJECT, "general"))
      ).toEqual({ web: [[event, { id: "n1" }]] });
    }
  );

  it.each([
    ["trackerUpdate", { action: "ack", instance: { id: "tr1" } }],
    ["trackerDefinitionUpdate", { definitionId: "td1" }],
  ])("sends %s to the web app", async (event, payload) => {
    expect(await heardOf(() => hubs.built.data.send(event, payload))).toEqual({
      web: [[event, payload]],
      overview: ping,
    });
  });

  it.each(["announcement", "notification"])(
    "sends %s to the web app and to alarm clients",
    async (event) => {
      const payload = { title: "Hello", message: "Lunch" };

      expect(await heardOf(() => hubs.built.alarm.send(event, payload))).toEqual({
        web: [[event, carrying(payload)]],
        alarm: [[event, carrying(payload)]],
      });
    }
  );

  it("sends an announcement written as a treatment to alarm clients alone", async () => {
    const payload = { title: "Announcement", message: "Lunch" };

    expect(await heardOf(() => hubs.built.alarm.send("treatment_announcement", payload))).toEqual({
      alarm: [["announcement", payload]],
    });
  });

  it.each([
    ["alarm", { level: 1, title: "High" }],
    ["urgent_alarm", { level: 2, title: "Urgent low" }],
    ["clear_alarm", { clear: true }],
  ])("sends %s to the web app and to alarm clients", async (event, payload) => {
    expect(await heardOf(() => hubs.built.alarm.send(event, payload))).toEqual({
      web: [[event, carrying(payload)]],
      alarm: [[event, carrying(payload)]],
      overview: ping,
    });
  });

  it("clears the overlay of the web app alone while an alarm still sounds elsewhere", async () => {
    expect(
      await heardOf(() => hubs.built.alarm.send("overlay_clear_alarm", { clear: true }))
    ).toEqual({
      web: [["clear_alarm", { clear: true }]],
      overview: ping,
    });
  });

  it.each([
    ["engine_alarm", "alarm", { level: 1, title: "High" }],
    ["engine_urgent_alarm", "urgent_alarm", { level: 2, title: "Urgent low" }],
    ["engine_clear_alarm", "clear_alarm", { clear: true }],
  ])("sends %s to alarm clients alone, as %s", async (event, heardAs, payload) => {
    expect(await heardOf(() => hubs.built.alarm.send(event, payload))).toEqual({
      alarm: [[heardAs, carrying(payload)]],
      overview: ping,
    });
  });

  it.each([
    ["syncProgress", { connectorId: "dexcom", phase: "Syncing" }],
    ["configChanged", { connectorName: "dexcom" }],
  ])("sends %s to the web app", async (event, payload) => {
    expect(await heardOf(() => hubs.built.config.send(event, payload))).toEqual({
      web: [[event, payload]],
    });
  });

  it("silences an alarm at the API with the level, group and time of an alarm client's ack", async () => {
    const { alarm } = await everyClient();

    alarm.emit("ack", 2, "excursion-1", 600_000);

    await vi.waitFor(() =>
      expect(hubs.built.alarm.invoked).toContainEqual([
        "AckFor",
        2,
        "excursion-1",
        600_000,
        { subjectId: SUBJECT, grantId: null },
      ])
    );
  });

  it("sends an alarm client that subscribes late the alarm the API says still sounds", async () => {
    hubs.sounding = { level: 2, title: "Urgent low" };
    const alarm = open("/alarm");
    await socketConnected(alarm);
    const heard = socketEvent(alarm, "urgent_alarm");

    await alarm.emitWithAck("subscribe", { accessToken: "aaps" });

    expect((await heard).args[0]).toMatchObject({ level: 2, title: "Urgent low" });
  });

  it("sends the web app and alarm clients the v2 alarm raised while the API was away", async () => {
    const { web, alarm: alarmClient } = await everyClient();
    const heard: Record<string, unknown>[] = [];
    for (const client of [web, alarmClient])
      client.on("urgent_alarm", (alarm: Record<string, unknown>) => heard.push(alarm));
    hubs.overlaySounding = [{ level: 2, title: "Urgent low", raiseId: "raise-1" }];

    hubs.built.alarm.close();

    await vi.waitFor(() => expect(heard).toHaveLength(2), { timeout: 4_000 });
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(heard).toHaveLength(2);
    for (const alarm of heard) {
      expect(alarm).toMatchObject({ level: 2, title: "Urgent low" });
      expect(alarm).not.toHaveProperty("raiseId");
    }
  });

  it("clears the alarm of a page that connects after the API sent the all-clear", async () => {
    hubs.overlayCleared = true;
    const grant = { tenantRelay: true, categories: [], historyClamped: false, mayAck: false };
    const web = open("/", { auth: { token: signHandshakeTicket(SECRET, HOST, TENANT_ID, grant) } });

    expect((await socketEvent(web, "clear_alarm")).args[0]).toEqual({ clear: true });
  });

  it("tells a classic client it is connected once the hub relays the storage events of its tenant", async () => {
    const classic = open("/");
    await socketEvent(classic, "connect_ack");
    const connected = socketEvent(classic, "connected");

    await classic.emitWithAck("authorize", { client: "LoopFollow", secret: "sha1" });

    expect((await connected).event).toBe("connected");
  });

  it("proves itself to each hub with the hash of the instance key", () => {
    const secret = createHash("sha256").update(SECRET).digest("hex");

    expect(hubs.built.data.invoked[0]).toEqual(["Authorize", expect.objectContaining({ secret })]);
    expect(hubs.built.alarm.invoked[0]).toEqual(["Subscribe", { secret }]);
    expect(hubs.built.config.headers).toMatchObject({
      "X-Instance-Key": secret,
      "X-Instance-Service": "nocturne-bridge",
      "X-Forwarded-Host": HOST,
    });
  });
});
