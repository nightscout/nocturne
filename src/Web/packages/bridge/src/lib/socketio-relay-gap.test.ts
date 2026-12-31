import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import type { Socket as ClientSocket } from "socket.io-client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import SocketIOServer from "./socketio-server.js";
import MessageTranslator from "./message-translator.js";
import { signHandshakeTicket, signOverviewTicket } from "./handshake-ticket.js";
import { connectClient, socketEvent } from "../test-stubs/socket-events.js";

const SECRET = "test-instance-key-0123456789";
const TENANT_ID = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1b";
const OTHER_TENANT_ID = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1c";

interface Doc {
  _id: string;
  insulin: number;
}

interface Follower {
  client: ClientSocket;
  /** What the client shows: its reads, with the live events on top. */
  held: Map<string, number>;
  /** How many times it read: on each connection, and when it is told to. */
  reads: number;
}

describe("a tenant's relay that is lost and comes back", () => {
  let server: SocketIOServer;
  let port: number;
  let relay: MessageTranslator;
  let stored: Map<string, number>;
  const clients: ClientSocket[] = [];

  beforeEach(async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => ({ ok: true, status: 200, headers: new Headers(), json: async () => ({}) }))
    );
    const http = createServer();
    server = new SocketIOServer(http, {}, "nocturne.run", null, SECRET, "http://api.internal");
    server.isCurrentTenant = async (_slug, id) => id === TENANT_ID;
    server.holdsTenantNow = (_slug, id) => id === TENANT_ID;
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    port = (http.address() as AddressInfo).port;
    relay = new MessageTranslator(server, "rhys", TENANT_ID);
    stored = new Map([
      ["edited", 1],
      ["deleted", 2],
    ]);
  });

  afterEach(async () => {
    for (const client of clients.splice(0)) client.disconnect();
    await server.stop();
    vi.unstubAllGlobals();
  });

  function open(namespace: string, slug: string, token?: string): ClientSocket {
    const client = connectClient(`http://127.0.0.1:${port}${namespace}`, {
      transports: ["websocket"],
      reconnectionDelay: 10,
      extraHeaders: { "X-Forwarded-Host": slug ? `${slug}.nocturne.run` : "nocturne.run" },
      ...(token ? { auth: { token } } : {}),
    });
    clients.push(client);
    return client;
  }

  /**
   * Reads on every connection, once `admit` has the client receive events, as the app and AAPS do,
   * and when the bridge says that the relay came back, which it tells only the app.
   */
  async function follow(client: ClientSocket, admit: () => Promise<unknown>): Promise<Follower> {
    const follower: Follower = { client, held: new Map(), reads: 0 };
    const hold = ({ doc }: { doc: Doc }) => follower.held.set(doc._id, doc.insulin);
    client.on("create", hold);
    client.on("update", hold);
    client.on("delete", ({ doc }: { doc: Doc }) => follower.held.delete(doc._id));
    const read = () => {
      follower.held = new Map(stored);
      follower.reads++;
    };
    client.on("connect", async () => {
      await admit();
      read();
    });
    client.on("relay_returned", read);
    await vi.waitFor(() => expect(follower.reads).toBe(1));
    return follower;
  }

  const kinds = {
    browser: (slug = "rhys", listen: (client: ClientSocket) => void = () => {}) => {
      const client = open(
        "",
        slug,
        signHandshakeTicket(SECRET, `${slug}.nocturne.run`, TENANT_ID, {
          tenantRelay: true,
          categories: ["treatments"],
          historyClamped: false,
          mayAck: false,
        })
      );
      listen(client);
      return follow(client, async () => {});
    },
    storage: (slug = "rhys") => {
      const client = open("/storage", slug);
      return follow(client, () =>
        client.emitWithAck("subscribe", { accessToken: "aaps-token", collections: ["treatments"] })
      );
    },
  };

  /** Shows that nothing has it read again: an event sent now arrives, and `reads` still holds. */
  async function hearsWithoutReading(follower: Follower, reads: number): Promise<void> {
    const heard = socketEvent(follower.client, "create");
    relay.handleStorageCreate({ colName: "treatments", doc: { _id: "probe", insulin: 9 } });
    await heard;
    expect(follower.reads).toBe(reads);
  }

  describe.each(["browser", "storage"] as const)("for a %s client", (kind) => {
    it("makes it read the edit, the delete and the new record it missed", async () => {
      relay.handleRelayState(true);
      const follower = await kinds[kind]();

      relay.handleRelayState(false);
      stored = new Map([
        ["edited", 5],
        ["new", 3],
      ]);
      relay.handleRelayState(true);

      await vi.waitFor(() => expect(follower.reads).toBe(2));
      expect(follower.held).toEqual(stored);
      await hearsWithoutReading(follower, 2);
    });

    it("waits for the relay, since a read at the loss can miss a later write", async () => {
      relay.handleRelayState(true);
      const follower = await kinds[kind]();

      relay.handleRelayState(false);
      await hearsWithoutReading(follower, 1);
    });

    it("covers a client that connected while the relay was away", async () => {
      relay.handleRelayState(true);
      relay.handleRelayState(false);
      const follower = await kinds[kind]();
      stored.set("new", 3);

      relay.handleRelayState(true);

      await vi.waitFor(() => expect(follower.held.get("new")).toBe(3));
    });

    it("leaves it open when the tenant's first relay comes", async () => {
      const follower = await kinds[kind]();

      relay.handleRelayState(false);
      relay.handleRelayState(true);

      await hearsWithoutReading(follower, 1);
    });

    it("makes one read again that waited long for the tenant's first relay", async () => {
      const waited = await kinds[kind]();
      vi.spyOn(Date, "now").mockReturnValue(Date.now() + 60_000);
      stored.set("new", 3);

      relay.handleRelayState(true);

      await vi.waitFor(() => expect(waited.held.get("new")).toBe(3));
      expect(waited.reads).toBe(2);
      vi.mocked(Date.now).mockRestore();
      await hearsWithoutReading(waited, 2);
    });

    it("leaves it open, however old, when the relay reports again without a loss", async () => {
      relay.handleRelayState(true);
      const follower = await kinds[kind]();
      vi.spyOn(Date, "now").mockReturnValue(Date.now() + 60_000);

      relay.handleRelayState(true);

      vi.mocked(Date.now).mockRestore();
      await hearsWithoutReading(follower, 1);
    });

    it("leaves it open when the relay reports again without a loss", async () => {
      relay.handleRelayState(true);
      relay.handleRelayState(false);
      relay.handleRelayState(true);
      const follower = await kinds[kind]();

      relay.handleRelayState(true);

      await hearsWithoutReading(follower, 1);
    });

    it("leaves it open when a new tenant's first relay takes over the slug", async () => {
      const earlier = new MessageTranslator(server, "rhys", OTHER_TENANT_ID);
      earlier.handleRelayState(true);
      earlier.handleRelayState(false);
      const follower = await kinds[kind]();

      relay.handleRelayState(true);

      await hearsWithoutReading(follower, 1);
    });

    it("leaves it open when the relay of another tenant comes back", async () => {
      relay.handleRelayState(true);
      const other = new MessageTranslator(server, "sam", OTHER_TENANT_ID);
      other.handleRelayState(true);
      const follower = await kinds[kind]();

      other.handleRelayState(false);
      other.handleRelayState(true);

      await hearsWithoutReading(follower, 1);
    });
  });

  it("keeps a browser's socket open, so an alarm raised at once still reaches it", async () => {
    relay.handleRelayState(true);
    const { client } = await kinds.browser();
    const { id } = client;
    const heard = socketEvent(client, "urgent_alarm");

    relay.handleRelayState(false);
    relay.handleRelayState(true);
    relay.handleAlarm("urgent_alarm", { level: 2, title: "Urgent Low" });

    await heard;
    expect(client.id).toBe(id);
  });

  describe("whose alarm was cleared meanwhile", () => {
    /** The all-clears a page hears; `probe` waits until everything sent before it arrived. */
    async function listen() {
      const heard: string[] = [];
      const { client } = await kinds.browser("rhys", (opened) => {
        for (const event of ["clear_alarm", "alarm", "urgent_alarm"])
          opened.on(event, () => heard.push(event));
      });
      const probe = async () => {
        await new Promise((resolve) => setTimeout(resolve, 20));
        const last = socketEvent(client, "create");
        relay.handleStorageCreate({ colName: "treatments", doc: { _id: "probe", insulin: 9 } });
        await last;
      };
      return { client, heard, probe };
    }

    it("tells a page that connects, and that page alone", async () => {
      relay.handleRelayState(true);
      const first = await listen();
      server.overlayAlarmCleared = async (slug) => slug === "rhys";

      const second = await listen();

      await vi.waitFor(() => expect(second.heard).toEqual(["clear_alarm"]));
      await first.probe();
      expect(first.heard).toEqual([]);
    });

    it.each(["the first relay", "the relay's return"])("tells every page at %s", async (when) => {
      if (when !== "the first relay") {
        relay.handleRelayState(true);
        relay.handleRelayState(false);
      }
      const { heard } = await listen();
      server.overlayAlarmCleared = async () => true;

      relay.handleRelayState(true);

      await vi.waitFor(() => expect(heard).toEqual(["clear_alarm"]));
    });

    it("tells nobody while the API says it sounds, does not know, or cannot be asked", async () => {
      relay.handleRelayState(true);
      const { heard, probe } = await listen();

      for (const answer of [async () => false, async () => Promise.reject(new Error("gone"))]) {
        server.overlayAlarmCleared = answer;
        relay.handleRelayState(false);
        relay.handleRelayState(true);
        await probe();
      }

      expect(heard).toEqual([]);
    });

    it("does not clear an alarm that was raised while the API was asked", async () => {
      relay.handleRelayState(true);
      const { heard, probe } = await listen();
      let answer!: (cleared: boolean) => void;
      server.overlayAlarmCleared = () => new Promise((resolve) => (answer = resolve));

      relay.handleRelayState(true);
      relay.handleAlarm("urgent_alarm", { level: 2, title: "Urgent Low" });
      answer(true);
      await probe();

      expect(heard).toEqual(["urgent_alarm"]);
    });

    it("clears it although another tenant's alarm was raised meanwhile", async () => {
      relay.handleRelayState(true);
      const { heard } = await listen();
      let answer!: (cleared: boolean) => void;
      server.overlayAlarmCleared = () => new Promise((resolve) => (answer = resolve));

      relay.handleRelayState(true);
      new MessageTranslator(server, "sam", OTHER_TENANT_ID).handleAlarm("alarm", { level: 1 });
      answer(true);

      await vi.waitFor(() => expect(heard).toEqual(["clear_alarm"]));
    });
  });

  it("pings the overview once when it comes back, and not when it first comes or is lost", async () => {
    const client = open(
      "/overview",
      "",
      signOverviewTicket(SECRET, "nocturne.run", {
        subjectId: "0a5f2c1e-1111-4222-8333-444455556666",
        tenantIds: [TENANT_ID, OTHER_TENANT_ID],
      })
    );
    const pings: string[] = [];
    client.on("overviewUpdate", ({ tenantId }: { tenantId: string }) => pings.push(tenantId));
    await socketEvent(client, "connect");

    relay.handleRelayState(true);
    relay.handleRelayState(false);
    server.broadcastOverviewUpdate(OTHER_TENANT_ID);
    relay.handleRelayState(true);
    relay.handleRelayState(true);
    server.broadcastOverviewUpdate(OTHER_TENANT_ID);

    await vi.waitFor(() => expect(pings).toHaveLength(3));
    expect(pings).toEqual([OTHER_TENANT_ID, TENANT_ID, OTHER_TENANT_ID]);
    expect(client.connected).toBe(true);
  });
});
