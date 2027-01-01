import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import type { Socket as ClientSocket } from "socket.io-client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import SocketIOServer from "./socketio-server.js";
import MessageTranslator from "./message-translator.js";
import { signHandshakeTicket, signOverviewTicket } from "./handshake-ticket.js";
import { connectClient, socketEvent } from "../test-stubs/socket-events.js";
import type { OverlayAlarms } from "../types.js";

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

  describe("and the v2 alarms of its web app and alarm clients", () => {
    /** The API's side: what sounds, and whether the last thing it sent the overlay is an all-clear. */
    let api: OverlayAlarms;
    let raises: number;

    beforeEach(() => {
      api = { cleared: false, sounding: [] };
      raises = 0;
      vi.stubGlobal(
        "fetch",
        vi.fn(async () => ({
          ok: true,
          status: 200,
          headers: new Headers(),
          json: async () => ({ tenantRelay: true, historyClamped: false }),
        }))
      );
      server.overlayAlarms = async (slug) => (slug === "rhys" ? structuredClone(api) : null);
    });

    /** Raises an alarm at the API; it reaches the bridge only when `relayed`. */
    function raise(title: string, relayed: boolean, level = 2) {
      const event = level === 2 ? "urgent_alarm" : "alarm";
      const alarm = { level, title, raiseId: `raise-${++raises}` };
      api = { cleared: false, sounding: [...api.sounding, { event, alarm }] };
      if (relayed) relay.handleAlarm(event, alarm);
    }

    /** Ends every alarm at the API by an all-clear. */
    function clear(relayed: boolean) {
      api = { cleared: true, sounding: [] };
      if (relayed) relay.handleClearAlarm({ clear: true });
    }

    type Kind = "browser" | "alarm";

    /** What a client hears; `probe` waits until everything sent before it arrived. */
    async function listen(kind: Kind) {
      const heard: string[] = [];
      const listenTo = (client: ClientSocket) => {
        client.on("clear_alarm", () => heard.push("clear"));
        for (const event of ["alarm", "urgent_alarm"])
          client.on(event, (alarm: Record<string, unknown>) => {
            expect(alarm).not.toHaveProperty("raiseId");
            heard.push(String(alarm.title));
          });
      };
      let client: ClientSocket;
      if (kind === "browser") ({ client } = await kinds.browser("rhys", listenTo));
      else {
        client = open("/alarm", "rhys");
        listenTo(client);
        await socketEvent(client, "connect");
        await client.emitWithAck("subscribe", { accessToken: "aaps-token" });
      }
      const probe = async () => {
        await new Promise((resolve) => setTimeout(resolve, 20));
        const last = socketEvent(client, "announcement");
        relay.handleAnnouncement({ title: "probe", message: "probe" });
        await last;
      };
      return { heard, probe };
    }

    /** Clients of both kinds that connected after the bridge had asked what sounds. */
    async function connected() {
      await relay.handleAlarmRelay();
      return Promise.all([listen("browser"), listen("alarm")]);
    }

    async function hear(clients: Awaited<ReturnType<typeof connected>>, expected: string[]) {
      for (const { heard, probe } of clients) {
        await probe();
        expect(heard).toEqual(expected);
      }
    }

    it("sends one raised in the gap when it is over, once", async () => {
      const clients = await connected();

      raise("in the gap", false);
      relay.handleAlarmRelay();
      await hear(clients, ["in the gap"]);
      relay.handleAlarmRelay();

      await hear(clients, ["in the gap"]);
    });

    it("sends neither the one heard just before the gap nor the one heard just after it twice", async () => {
      const clients = await connected();

      raise("before", true);
      raise("first in the gap", false);
      raise("last in the gap", false);
      relay.handleAlarmRelay();
      raise("after", true);

      await vi.waitFor(() => expect(clients[1].heard).toHaveLength(4));
      for (const { heard, probe } of clients) {
        await probe();
        expect(heard.toSorted()).toEqual([
          "after",
          "before",
          "first in the gap",
          "last in the gap",
        ]);
      }
    });

    it("sends one that the API raised as the bridge asked, by whichever way it comes first", async () => {
      const clients = await connected();
      let answer!: (answer: OverlayAlarms) => void;
      server.overlayAlarms = () => new Promise((resolve) => (answer = resolve));

      relay.handleAlarmRelay();
      raise("live first", true);
      answer(structuredClone(api));
      await hear(clients, ["live first"]);

      relay.handleAlarmRelay();
      raise("answer first", false);
      answer(structuredClone(api));
      await hear(clients, ["live first", "answer first"]);
      relay.handleAlarm("urgent_alarm", api.sounding[1].alarm);

      await hear(clients, ["live first", "answer first"]);
    });

    it("sends one raised again under the same title, since it is another raise", async () => {
      const clients = await connected();
      raise("low", true);

      api.sounding = [];
      raise("low", false);
      relay.handleAlarmRelay();

      await hear(clients, ["low", "low"]);
    });

    it("does not send one that was cleared or acknowledged in the gap", async () => {
      const clients = await connected();
      const [page, alarmClient] = clients;

      raise("in the gap", false);
      clear(false);
      relay.handleAlarmRelay();

      await hear([page], ["clear"]);
      await hear([alarmClient], []);
    });

    it("sends the all-clear before an alarm of another group that sounds on", async () => {
      const [page] = await connected();
      raise("before", true);

      raise("in the gap", false);
      api = { cleared: true, sounding: api.sounding.slice(1) };
      relay.handleAlarmRelay();

      await hear([page], ["before", "clear", "in the gap"]);
    });

    it("sends the most severe one last", async () => {
      const clients = await connected();
      raise("warning", false, 1);
      raise("urgent", false, 2);

      relay.handleAlarmRelay();

      await hear(clients, ["warning", "urgent"]);
    });

    it.each(["everyone", "the overlay"])(
      "asks again when an all-clear for %s comes while the API is asked",
      async (reach) => {
        const clients = await connected();
        const answers: ((answer: OverlayAlarms) => void)[] = [];
        server.overlayAlarms = () => new Promise((resolve) => answers.push(resolve));
        raise("in the gap", false);
        const stale = structuredClone(api);

        relay.handleAlarmRelay();
        clear(reach === "everyone");
        if (reach === "the overlay") relay.handleOverlayClearAlarm({ clear: true });
        answers[0](stale);
        await vi.waitFor(() => expect(answers).toHaveLength(2));
        answers[1](structuredClone(api));

        for (const { heard, probe } of clients) {
          await probe();
          expect(heard).not.toContain("in the gap");
        }
      }
    );

    it.each(["it does not know", "it cannot be asked"])("sends nothing when %s", async (when) => {
      const clients = await connected();
      server.overlayAlarms = async () => {
        if (when === "it cannot be asked") throw new Error("gone");
        return { cleared: false, sounding: [] };
      };

      relay.handleAlarmRelay();

      await hear(clients, []);
    });

    it("asks again after a question that failed", async () => {
      const clients = await connected();
      server.alarmQuestionRetryMs = 10;
      raise("in the gap", false);
      const { overlayAlarms } = server;
      let failures = 2;
      server.overlayAlarms = async (slug) => {
        if (failures-- > 0) throw new Error("gone");
        return overlayAlarms(slug);
      };

      await relay.handleAlarmRelay();

      await vi.waitFor(() => expect(clients[1].heard).toHaveLength(1));
      await hear(clients, ["in the gap"]);
    });

    it("knows an alarm it sent by a group that the API keeps cut", async () => {
      const clients = await connected();
      const alarm = { level: 2, title: "long group", group: "g".repeat(500), raiseId: "long" };
      relay.handleAlarm("urgent_alarm", alarm);
      api.sounding = [
        { event: "urgent_alarm", alarm: { ...alarm, group: alarm.group.slice(0, 100) } },
      ];

      await relay.handleAlarmRelay();

      await hear(clients, ["long group"]);
    });

    it("knows an alarm it sent however many others came after it", async () => {
      const clients = await connected();
      raise("sounds on", true);
      const [soundsOn] = api.sounding;
      for (let i = 0; i < 600; i++) raise("again and again", true, 1);

      api.sounding = [soundsOn];
      await relay.handleAlarmRelay();

      for (const { heard, probe } of clients) {
        await probe();
        expect(heard.filter((title) => title === "sounds on")).toHaveLength(1);
      }
    });

    it("reaches an alarm client before the transport it shares with /storage is closed", async () => {
      await connected();
      relay.handleRelayState(true);
      const storage = open("/storage", "rhys");
      await storage.emitWithAck("subscribe", { accessToken: "a", collections: ["treatments"] });
      const shared = storage.io.socket("/alarm");
      clients.push(shared);
      const heard: string[] = [];
      shared.on("urgent_alarm", ({ title }: { title: string }) => heard.push(title));
      await shared.emitWithAck("subscribe", { accessToken: "a" });
      relay.handleRelayState(false);
      raise("in the gap", false);
      const { overlayAlarms } = server;
      server.overlayAlarms = async (slug) => {
        await new Promise((resolve) => setTimeout(resolve, 30));
        return overlayAlarms(slug);
      };

      await relay.handleAlarmRelay();
      relay.handleRelayState(true);

      await vi.waitFor(() => expect(heard).toEqual(["in the gap"]));
    });

    it("sends another tenant's clients nothing", async () => {
      const clients = await connected();
      const other = new MessageTranslator(server, "sam", OTHER_TENANT_ID);
      server.overlayAlarms = async (slug) =>
        slug === "sam"
          ? {
              cleared: false,
              sounding: [{ event: "alarm", alarm: { title: "Sam's", raiseId: "s" } }],
            }
          : null;

      other.handleAlarmRelay();

      await hear(clients, []);
    });

    it("drops the answer of a tenant whose slug names another by then", async () => {
      let answer!: (answer: OverlayAlarms) => void;
      server.overlayAlarms = () => new Promise((resolve) => (answer = resolve));
      relay.handleAlarmRelay();
      server.disconnectTenant("rhys");
      const heardBefore = answer;
      server.overlayAlarms = async () => null;
      const clients = await connected();

      raise("the earlier tenant's", false);
      heardBefore(structuredClone(api));

      await hear(clients, []);
    });

    describe("after a restart of the bridge", () => {
      it("sends clients that wait each alarm that sounds, since it cannot tell who heard it", async () => {
        const clients = await Promise.all([listen("browser"), listen("alarm")]);
        raise("before the restart", false);

        relay.handleAlarmRelay();

        await hear(clients, ["before the restart"]);
      });

      it("sends it to clients that come back later, until it is cleared", async () => {
        raise("before the restart", false);
        const clients = await connected();
        await hear(clients, ["before the restart"]);

        clear(true);
        const later = await Promise.all([listen("browser"), listen("alarm")]);

        await hear([later[0]], ["clear"]);
        await hear([later[1]], []);
      });

      it("sends it to no client that connects long after", async () => {
        raise("before the restart", false);
        await relay.handleAlarmRelay();
        const now = Date.now();
        vi.spyOn(Date, "now").mockImplementation(() => now + 11 * 60_000);

        const later = [await listen("alarm")];

        vi.mocked(Date.now).mockRestore();
        await hear(later, []);
      });

      it("sends it one raised before it came back while the API still waits to be asked", async () => {
        raise("nobody was connected", true);

        await hear(await Promise.all([listen("browser"), listen("alarm")]), [
          "nobody was connected",
        ]);
      });

      it("counts the time for clients to come back from the restart, not from a later gap", async () => {
        await relay.handleAlarmRelay();
        const now = Date.now();
        vi.spyOn(Date, "now").mockImplementation(() => now + 11 * 60_000);
        raise("in a later gap", false);
        await relay.handleAlarmRelay();

        const later = [await listen("alarm")];

        vi.mocked(Date.now).mockRestore();
        await hear(later, []);
      });

      it.each([true, false])(
        "sends a client that comes back one raised before it did, when the API was asked: %s",
        async (asked) => {
          if (asked) await relay.handleAlarmRelay();
          raise("nobody was connected", true);
          if (!asked) await relay.handleAlarmRelay();

          await hear(await Promise.all([listen("browser"), listen("alarm")]), [
            "nobody was connected",
          ]);
        }
      );

      it("still sends the alarm of an alert rule when the API cannot say what v2 alarms sound", async () => {
        raise("before the restart", false);
        await relay.handleAlarmRelay();
        server.overlayAlarms = async () => Promise.reject(new Error("gone"));
        server.currentAlarm = async () => ({ event: "alarm", alarm: { title: "a rule's" } });

        await hear([await listen("alarm")], ["a rule's"]);
      });
    });

    it("tells a page that connects of the all-clear, and that page alone", async () => {
      const [first] = await connected();
      clear(false);

      const second = await listen("browser");

      await vi.waitFor(() => expect(second.heard).toEqual(["clear"]));
      await hear([first], []);
    });

    it("does not clear an alarm that was raised while the API was asked", async () => {
      const [page] = await connected();
      let answer!: (answer: OverlayAlarms) => void;
      server.overlayAlarms = () => new Promise((resolve) => (answer = resolve));

      relay.handleAlarmRelay();
      raise("new", true);
      answer({ cleared: true, sounding: [] });

      await hear([page], ["new"]);
    });

    it("clears it although another tenant's alarm was raised meanwhile", async () => {
      const [page] = await connected();
      let answer!: (answer: OverlayAlarms) => void;
      server.overlayAlarms = () => new Promise((resolve) => (answer = resolve));

      relay.handleAlarmRelay();
      new MessageTranslator(server, "sam", OTHER_TENANT_ID).handleAlarm("alarm", { level: 1 });
      answer({ cleared: true, sounding: [] });

      await hear([page], ["clear"]);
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
