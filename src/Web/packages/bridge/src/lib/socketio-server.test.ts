import { createHmac } from "node:crypto";
import { describe, it, expect, vi, afterEach } from "vitest";
import { createServer } from "http";
import type { AddressInfo } from "node:net";
import type { Socket as ClientSocket } from "socket.io-client";
import SocketIOServer, {
  isShareHost,
  isWrappedHost,
  pickHandshakeHost,
  resolveTenantSlug,
  overviewReads,
  MAX_WAITING_RETROS,
  SHARE_REALTIME_UNSUPPORTED,
  WRAPPED_REALTIME_UNSUPPORTED,
} from "./socketio-server.js";
import { signHandshakeTicket, signOverviewTicket, type RealtimeGrant } from "./handshake-ticket.js";
import MessageTranslator from "./message-translator.js";
import { connectClient, socketDisconnected, socketEvent } from "../test-stubs/socket-events.js";

const SECRET = "test-instance-key-0123456789";
const TENANT_ID = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1b";
const OTHER_TENANT_ID = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1c";
const OVERVIEW_SUBJECT = "0a5f2c1e-1111-4222-8333-444455556666";

/**
 * One relay of each tracker and alarm event the overview row shows, as a tenant's SignalR client
 * hands it over.
 */
const overviewPingingRelays: Record<string, (relay: MessageTranslator) => void> = {
  trackerUpdate: (relay) => relay.handleTrackerUpdate({ action: "ack", instance: { id: "tr1" } }),
  trackerDefinitionUpdate: (relay) => relay.handleTrackerDefinitionUpdate({ id: "td1" }),
  alarm: (relay) => relay.handleAlarm("alarm", { level: 1, title: "High" }),
  urgent_alarm: (relay) => relay.handleAlarm("urgent_alarm", { level: 2, title: "Urgent High" }),
  clear_alarm: (relay) => relay.handleClearAlarm({ clear: true }),
  "engine alarm": (relay) =>
    relay.handleEngineAlarm("urgent_alarm", { level: 2, title: "Urgent Low" }),
  "engine clear alarm": (relay) => relay.handleEngineClearAlarm({ clear: true }),
};

/** The server, with `TENANT_ID` as the tenant every slug names. */
function servingTenant(server: SocketIOServer): SocketIOServer {
  server.isCurrentTenant = async (_slug, id) => id === TENANT_ID;
  server.holdsTenantNow = (_slug, id) => id === TENANT_ID;
  return server;
}

/** Two handshakes, each given SOCKET_EVENT_TIMEOUT_MS, with room for a machine under load. */
const HANDSHAKE_CASE_TIMEOUT_MS = 20_000;

/** Why the server turned `client` away: the handshake error's message, else the event that ended it. */
async function refusal(client: ClientSocket): Promise<string> {
  const { event, args } = await socketEvent(client, "connect_error", "disconnect", "connect");
  return event === "connect_error"
    ? (args[0] as Error).message
    : `${event} ${String(args[0] ?? "")}`.trim();
}

function grant(tenantRelay: boolean, extra: Partial<RealtimeGrant> = {}): RealtimeGrant {
  return {
    tenantRelay,
    categories: [],
    trackers: false,
    connectors: false,
    notificationKinds: [],
    historyClamped: false,
    mayAck: false,
    ...extra,
  };
}

describe("resolveTenantSlug", () => {
  const base = "nocturne.run";

  it("resolves a subdomain to its slug", () => {
    expect(resolveTenantSlug("rhys.nocturne.run", base, null)).toBe("rhys");
  });

  it("resolves the apex domain to the tenant the API serves there", () => {
    expect(resolveTenantSlug("nocturne.run", base, "only")).toBe("only");
  });

  it("returns null on the apex when the API serves no tenant there", () => {
    expect(resolveTenantSlug("nocturne.run", base, null)).toBeNull();
  });

  it("returns null for a foreign domain", () => {
    expect(resolveTenantSlug("evil.com", base, "only")).toBeNull();
  });

  it("ignores a port on the host", () => {
    expect(resolveTenantSlug("rhys.nocturne.run:443", base, null)).toBe("rhys");
  });
});

describe("isShareHost", () => {
  const base = "nocturne.run";

  it("names a {token}.share.{baseDomain} host a share host", () => {
    expect(isShareHost("abc123.share.nocturne.run", base)).toBe(true);
    expect(isShareHost("ABC123.SHARE.nocturne.run:443", base)).toBe(true);
  });

  it.each([
    "share.nocturne.run",
    "rhys.nocturne.run",
    "nocturne.run",
    "abc.share.evil.com",
    "a.b.share.nocturne.run",
  ])("does not name %s a share host", (host) => {
    expect(isShareHost(host, base)).toBe(false);
  });

  it("does not name a missing host a share host", () => {
    expect(isShareHost(undefined, base)).toBe(false);
  });
});

describe("isWrappedHost", () => {
  const base = "nocturne.run";

  it("names wrapped.{baseDomain} the wrapped host, ports and case ignored", () => {
    expect(isWrappedHost("wrapped.nocturne.run", base)).toBe(true);
    expect(isWrappedHost("WRAPPED.nocturne.run:443", base)).toBe(true);
  });

  it.each([
    "nocturne.run",
    "rhys.nocturne.run",
    "wrapped.evil.com",
    "x.wrapped.nocturne.run",
    "wrapped2.nocturne.run",
  ])("does not name %s the wrapped host", (host) => {
    expect(isWrappedHost(host, base)).toBe(false);
  });

  it("does not name a missing host the wrapped host", () => {
    expect(isWrappedHost(undefined, base)).toBe(false);
  });
});

describe("pickHandshakeHost", () => {
  it("prefers X-Forwarded-Host over Host", () => {
    expect(pickHandshakeHost({ "x-forwarded-host": "rhys.nocturne.run", host: "web:5173" })).toBe(
      "rhys.nocturne.run"
    );
  });

  it("falls back to Host when no forwarded host is present", () => {
    expect(pickHandshakeHost({ host: "rhys.nocturne.run" })).toBe("rhys.nocturne.run");
  });

  it("takes the first value when the forwarded host is repeated", () => {
    expect(pickHandshakeHost({ "x-forwarded-host": ["a.nocturne.run", "b.nocturne.run"] })).toBe(
      "a.nocturne.run"
    );
  });

  it("returns undefined when no host header is present", () => {
    expect(pickHandshakeHost({})).toBeUndefined();
  });
});

type HandshakeHeaders = Record<string, string | string[] | undefined>;

function makeServer(apexTenantSlug: string | null = null): SocketIOServer {
  return servingTenant(
    new SocketIOServer(createServer(), {}, "nocturne.run", apexTenantSlug, SECRET)
  );
}

function fakeSocket(
  headers: HandshakeHeaders,
  auth: { token?: string } = {},
  query: { token?: string } = {}
) {
  return {
    id: "sock1",
    handshake: { headers, auth, query },
    data: {} as Record<string, unknown>,
    join: vi.fn(),
    on: vi.fn(),
    emit: vi.fn(),
  };
}

/** Admits `socket` through the handshake, then hands it to the server's own connection handler. */
async function connect(server: SocketIOServer, socket: ReturnType<typeof fakeSocket>) {
  await server.start();
  const next = vi.fn();
  await server.authorizeHandshake(socket as never, next);
  const handlers = server.getIO()!.of("/").listeners("connection");
  expect(handlers).toHaveLength(1);
  handlers[0](socket);
  await server.stop();
  return next;
}

/** A ticket signed with the instance key but carrying no admission, as minted before it existed. */
function ticketWithoutAdmission(host: string): string {
  const payload = Buffer.from(
    JSON.stringify({ h: host, t: TENANT_ID, exp: Date.now() + 60_000 }),
    "utf-8"
  ).toString("base64url");
  return `${payload}.${createHmac("sha256", SECRET).update(payload).digest("hex")}`;
}

describe("SocketIOServer.authorizeHandshake", () => {
  it("rejects when the host resolves to no tenant", async () => {
    const server = makeServer();
    const next = vi.fn();

    await server.authorizeHandshake(
      fakeSocket(
        { host: "evil.com" },
        { token: signHandshakeTicket(SECRET, "evil.com", TENANT_ID, grant(true)) }
      ) as never,
      next
    );

    expect(next).toHaveBeenCalledTimes(1);
    expect(next.mock.calls[0][0]).toBeInstanceOf(Error);
    expect(next.mock.calls[0][0].message).toBe("tenant_unresolved");
  });

  it("admits a connection with no ticket but leaves it unauthorized", async () => {
    // Legacy clients send credentials only after connecting, so the socket is
    // allowed in — but it must not be authorized, which is what joins it to the
    // tenant room. Until `authorize` succeeds it receives nothing.
    const server = makeServer();
    const next = vi.fn();
    const socket = fakeSocket({ "x-forwarded-host": "rhys.nocturne.run" });

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.data.pendingTenantSlug).toBe("rhys");
  });

  it("rejects a tampered ticket", async () => {
    // A ticket that was offered but doesn't verify is still rejected outright —
    // only a connection offering no ticket at all falls through to the legacy path.
    const server = makeServer();
    const next = vi.fn();
    const ticket = signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true));
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: ticket.slice(0, -1) + (ticket.endsWith("a") ? "b" : "a") }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next.mock.calls[0][0].message).toBe("unauthorized");
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.data.pendingTenantSlug).toBeUndefined();
  });

  it("rejects a ticket minted for a different host (no cross-tenant replay)", async () => {
    const server = makeServer();
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "someone-else.nocturne.run", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next.mock.calls[0][0].message).toBe("unauthorized");
    expect(socket.data.tenantSlug).toBeUndefined();
  });

  it("rejects an expired ticket so the client refetches instead of going quiet", async () => {
    const server = makeServer();
    const next = vi.fn();
    // Sign a ticket that expired one minute ago.
    const expired = signHandshakeTicket(
      SECRET,
      "rhys.nocturne.run",
      TENANT_ID,
      grant(true),
      -60_000
    );
    const socket = fakeSocket({ "x-forwarded-host": "rhys.nocturne.run" }, { token: expired });

    await server.authorizeHandshake(socket as never, next);

    expect(next.mock.calls[0][0].message).toBe("unauthorized");
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.data.pendingTenantSlug).toBeUndefined();
  });

  it("admits a valid ticket and tags the socket with its tenant", async () => {
    const server = makeServer();
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBe("rhys");
  });

  it("rejects a ticket for a tenant its slug no longer names, asking about the slug the host resolved to", async () => {
    const server = makeServer();
    const isCurrentTenant = vi.fn(async (_slug: string, id: string) => id === TENANT_ID);
    server.isCurrentTenant = isCurrentTenant;
    const next = vi.fn();
    const replaced = "0198a3c4-0000-7000-8000-000000000000";
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", replaced, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(isCurrentTenant).toHaveBeenCalledWith("rhys", replaced);
    expect(next).toHaveBeenCalledWith(expect.objectContaining({ message: "unauthorized" }));
    expect(socket.data.tenantSlug).toBeUndefined();
  });

  it("refuses a ticket whose tenant list changed between the check and the grant", async () => {
    const server = makeServer();
    const recreated = "0198a3c4-0000-7000-8000-000000000001";
    let current = TENANT_ID;
    server.holdsTenantNow = (_slug, id) => id === current;
    server.isCurrentTenant = async (_slug, id) => {
      const held = id === current;
      current = recreated;
      return held;
    };
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledTimes(1);
    expect(next).toHaveBeenCalledWith(expect.objectContaining({ message: "unauthorized" }));
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.data.tenantRelay).toBeUndefined();
  });

  it("rejects every ticket until it is told which tenant a slug names", async () => {
    const server = new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET);
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith(expect.objectContaining({ message: "unauthorized" }));
  });

  it("ignores a port difference between the ticket and the connection host", async () => {
    const server = makeServer();
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run:443", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBe("rhys");
  });

  it("admits an apex connection for the sole tenant with an apex ticket", async () => {
    const server = makeServer("only");
    const next = vi.fn();
    const socket = fakeSocket(
      { host: "nocturne.run" },
      { token: signHandshakeTicket(SECRET, "nocturne.run", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBe("only");
  });

  it("joins a member ticket to the tenant room", async () => {
    const server = makeServer();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true)) }
    );

    await connect(server, socket);

    expect(socket.join).toHaveBeenCalledWith("tenant:rhys");
  });

  it("joins a member ticket to its own subject room only", async () => {
    const server = makeServer();
    const subjectA = "0a5f2c1e-1111-4222-8333-444455556666";
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {
        token: signHandshakeTicket(
          SECRET,
          "rhys.nocturne.run",
          TENANT_ID,
          grant(true, { subjectId: subjectA, notificationKinds: ["general", "alerts"] })
        ),
      }
    );

    await connect(server, socket);

    const rooms = socket.join.mock.calls.map(([room]) => String(room));
    expect(rooms).toContain("tenant:rhys");
    expect(rooms.filter((room) => room.includes(":subject:"))).toEqual([
      `tenant:rhys:subject:${subjectA}:general`,
      `tenant:rhys:subject:${subjectA}:alerts`,
    ]);
    expect(socket.data.subjectId).toBe(subjectA);
  });

  it("joins a member ticket to the category rooms it was granted", async () => {
    const server = makeServer();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {
        token: signHandshakeTicket(
          SECRET,
          "rhys.nocturne.run",
          TENANT_ID,
          grant(true, { categories: ["entries", "care"] })
        ),
      }
    );

    await connect(server, socket);

    const categoryRooms = socket.join.mock.calls
      .map(([room]) => String(room))
      .filter((room) => room.includes(":category:"));
    expect(categoryRooms).toEqual(["tenant:rhys:category:entries", "tenant:rhys:category:care"]);
  });

  it("joins a history-clamped member ticket to the tenant room and no category room", async () => {
    const server = makeServer();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {
        token: signHandshakeTicket(
          SECRET,
          "rhys.nocturne.run",
          TENANT_ID,
          grant(true, { categories: ["entries", "care"], historyClamped: true })
        ),
      }
    );

    await connect(server, socket);

    expect(socket.join).toHaveBeenCalledWith("tenant:rhys");
    expect(socket.join.mock.calls.some(([room]) => String(room).includes(":category:"))).toBe(
      false
    );
  });

  it("joins no subject room for a ticket without a subject", async () => {
    const server = makeServer();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true)) }
    );

    await connect(server, socket);

    expect(socket.data.subjectId).toBeUndefined();
    expect(socket.join.mock.calls.some(([room]) => String(room).includes(":subject:"))).toBe(false);
  });

  it.each([
    [
      "a restricted ticket",
      () => signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(false)),
    ],
    ["a ticket carrying no admission", () => ticketWithoutAdmission("rhys.nocturne.run")],
    [
      "a restricted ticket naming a subject",
      () =>
        signHandshakeTicket(
          SECRET,
          "rhys.nocturne.run",
          TENANT_ID,
          grant(false, { subjectId: "0a5f2c1e-1111-4222-8333-444455556666" })
        ),
    ],
    [
      "a restricted ticket whose grant is history-clamped",
      () =>
        signHandshakeTicket(
          SECRET,
          "rhys.nocturne.run",
          TENANT_ID,
          grant(false, { categories: ["entries"], historyClamped: true })
        ),
    ],
  ])("admits %s but keeps it out of every room", async (_case, mint) => {
    // The tenant room carries every category and every member's in-app
    // notifications; a guest link holds single categories.
    const server = makeServer();
    const socket = fakeSocket({ "x-forwarded-host": "rhys.nocturne.run" }, { token: mint() });

    const next = await connect(server, socket);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBe("rhys");
    expect(socket.join).not.toHaveBeenCalled();
  });

  it("joins a restricted ticket to exactly the category rooms it was granted", async () => {
    const server = makeServer();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {
        token: signHandshakeTicket(
          SECRET,
          "rhys.nocturne.run",
          TENANT_ID,
          grant(false, {
            categories: ["entries", "glucose"],
            subjectId: "0a5f2c1e-1111-4222-8333-444455556666",
          })
        ),
      }
    );

    await connect(server, socket);

    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys:category:entries",
      "tenant:rhys:category:glucose",
    ]);
  });

  it("refuses a restricted ticket whose categories were widened after signing", async () => {
    const server = makeServer();
    const next = vi.fn();
    const ticket = signHandshakeTicket(
      SECRET,
      "rhys.nocturne.run",
      TENANT_ID,
      grant(false, { categories: ["entries"] })
    );
    const [payloadB64, sig] = ticket.split(".");
    const payload = JSON.parse(Buffer.from(payloadB64, "base64url").toString("utf-8"));
    const widened = Buffer.from(
      JSON.stringify({ ...payload, categories: ["entries", "care", "devicestatus"] }),
      "utf-8"
    ).toString("base64url");
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: `${widened}.${sig}` }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next.mock.calls[0][0].message).toBe("unauthorized");
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.data.categories).toBeUndefined();
  });

  it("joins no room for a signed restricted ticket missing its categories", async () => {
    const server = makeServer();
    const payload = Buffer.from(
      JSON.stringify({
        h: "rhys.nocturne.run",
        t: TENANT_ID,
        exp: Date.now() + 60_000,
        tenantRelay: false,
        historyClamped: false,
      }),
      "utf-8"
    ).toString("base64url");
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      { token: `${payload}.${createHmac("sha256", SECRET).update(payload).digest("hex")}` }
    );

    await connect(server, socket);

    expect(socket.data.tenantSlug).toBe("rhys");
    expect(socket.join).not.toHaveBeenCalled();
  });

  it("admits a legacy access token in the query unauthorized, keeping it for authorize", async () => {
    const server = makeServer();
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {},
      { token: "loopfollow-a1b2c3d4e5f60718" }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.data.pendingTenantSlug).toBe("rhys");
    expect(socket.data.handshakeToken).toBe("loopfollow-a1b2c3d4e5f60718");
  });

  it("still rejects a tampered ticket in the query", async () => {
    const server = makeServer();
    const next = vi.fn();
    const ticket = signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true));
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {},
      { token: ticket.slice(0, -1) + (ticket.endsWith("a") ? "b" : "a") }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next.mock.calls[0][0].message).toBe("unauthorized");
    expect(socket.data.pendingTenantSlug).toBeUndefined();
    expect(socket.data.handshakeToken).toBeUndefined();
  });

  it("admits a valid ticket in the query as a ticket", async () => {
    const server = makeServer();
    const next = vi.fn();
    const socket = fakeSocket(
      { "x-forwarded-host": "rhys.nocturne.run" },
      {},
      { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, grant(true)) }
    );

    await server.authorizeHandshake(socket as never, next);

    expect(next).toHaveBeenCalledWith();
    expect(socket.data.tenantSlug).toBe("rhys");
    expect(socket.data.handshakeToken).toBeUndefined();
  });
});

/** Times inside the data a classic client holds, which a delta is limited to. */
const EARLIER = Date.now() - 120_000;
const LATER = EARLIER + 60_000;
const AHEAD = EARLIER + 86_400_000;

describe("SocketIOServer legacy LoopFollow connection", () => {
  const clients: ClientSocket[] = [];
  const TOKEN = "loopfollow-a1b2c3d4e5f60718";

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
    vi.unstubAllGlobals();
  });

  async function listening() {
    const http = createServer();
    const server = servingTenant(
      new SocketIOServer(
        http,
        { legacyDeltaWindowMs: 20 },
        "nocturne.run",
        null,
        SECRET,
        "http://api.internal"
      )
    );
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    return { server, port: (http.address() as AddressInfo).port };
  }

  /**
   * Connects with a query token. LoopFollow also supplies it as `secret` on `authorize`.
   * `initialUpdates` holds the `dataUpdate`s that arrived before the ack, `updates` the rest.
   */
  async function loopFollow(port: number, token: string, authorize: Record<string, unknown> = {}) {
    const client = connectClient(`http://127.0.0.1:${port}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
      query: { token },
    });
    clients.push(client);
    const initialUpdates: unknown[] = [];
    const updates: unknown[] = [];
    let received = initialUpdates;
    const events: string[] = [];
    client.on("dataUpdate", (payload: unknown) => received.push(payload));
    client.onAny((event: string) => events.push(event));
    const disconnected = new Promise<void>((resolve) => client.once("disconnect", () => resolve()));
    await socketEvent(client, "connect_ack");
    const authorized: unknown = await client.emitWithAck("authorize", {
      client: "LoopFollow",
      history: 1,
      ...authorize,
    });
    events.push("ack");
    received = updates;
    /** Resolves once `count` deltas have arrived, in the order the server sent them. */
    const deltasArrived = async (count: number) => {
      while (updates.length < count) await socketEvent(client, "dataUpdate");
    };
    return { client, initialUpdates, updates, events, authorized, disconnected, deltasArrived };
  }

  const DDATA = {
    sgvs: [{ _id: "e1", sgv: 120, mills: 1000 }],
    treatments: [],
    devicestatus: [],
    food: [],
  };

  /**
   * Answers the admission with `grant` (or `grantsByToken` for the token that has one), and each
   * other API path from `reads` (a status alone for a refusal).
   */
  function admitting(
    grant: Record<string, unknown>,
    reads: Record<string, unknown> = { "/api/v2/ddata": DDATA },
    grantsByToken: Record<string, Record<string, unknown>> = {}
  ) {
    const fetchMock = vi.fn((url: URL) => {
      const body =
        url.pathname === "/api/v4/me/realtime-admission"
          ? (grantsByToken[url.searchParams.get("token") ?? ""] ?? grant)
          : reads[url.pathname];
      if (typeof body === "number") return Promise.resolve({ ok: false, status: body });
      if (body === undefined) return Promise.resolve({ ok: false, status: 404 });
      return Promise.resolve({
        ok: true,
        status: 200,
        json: () => Promise.resolve(structuredClone(body)),
      });
    });
    vi.stubGlobal("fetch", fetchMock);
    return fetchMock;
  }

  function readOf(fetchMock: ReturnType<typeof admitting>, pathname: string) {
    const call = fetchMock.mock.calls.find(([url]) => url.pathname === pathname);
    return call && { url: call[0], init: (call as unknown as [URL, RequestInit])[1] };
  }

  const FULL_GRANT = {
    tenantRelay: true,
    categories: [
      "entries",
      "treatments",
      "devicestatus",
      "profiles",
      "glucose",
      "care",
      "device",
      "therapy",
    ],
    historyClamped: false,
    read: true,
    write: true,
    writeTreatment: true,
  };

  it("authorizes on its query token and is told it is connected", async () => {
    const fetchMock = admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { events, authorized } = await loopFollow(port, TOKEN);

    expect(authorized).toEqual({ read: true, write: true, write_treatment: true });
    expect(new URL(String(fetchMock.mock.calls[0][0])).searchParams.get("token")).toBe(TOKEN);
    expect(events).toContain("connected");
    await server.stop();
  });

  it("receives the storage events of a loop cycle as one delta per collection", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    const relay = new MessageTranslator(server, "rhys");

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    relay.handleStorageCreate({
      colName: "entries",
      doc: { _id: "e2", type: "sgv", sgv: 124, date: LATER },
    });
    relay.handleStorageCreate({
      colName: "entries",
      doc: { _id: "e1", type: "sgv", sgv: 120, date: EARLIER },
    });
    relay.handleStorageCreate({
      colName: "glucose",
      recordType: "sensorGlucose",
      doc: { id: "g1" },
    });
    relay.handleStorageCreate({ colName: "devicestatus", doc: { _id: "d1", mills: LATER } });
    relay.handleStorageUpdate({
      colName: "treatments",
      doc: { _id: "t1", eventType: "Carb Correction", mills: LATER },
    });
    await deltasArrived(3);

    expect(updates).toEqual([
      {
        delta: true,
        sgvs: [
          { _id: "e1", type: "sgv", sgv: 120, date: EARLIER, mills: EARLIER, mgdl: 120 },
          { _id: "e2", type: "sgv", sgv: 124, date: LATER, mills: LATER, mgdl: 124 },
        ],
      },
      { delta: true, devicestatus: [{ _id: "d1", mills: LATER }] },
      {
        delta: true,
        treatments: [{ _id: "t1", eventType: "Carb Correction", mills: LATER, action: "update" }],
      },
    ]);
    await server.stop();
  });

  it("puts a reading flagged beyond the clock-skew bound in the delta, without the flag", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    const relay = new MessageTranslator(server, "rhys");

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    relay.handleStorageCreate({
      colName: "entries",
      doc: { _id: "e1", type: "sgv", sgv: 120, date: EARLIER },
    });
    relay.handleStorageCreate({
      colName: "entries",
      beyondClockSkew: true,
      doc: { _id: "e2", type: "sgv", sgv: 124, date: AHEAD },
    });
    await deltasArrived(1);

    expect(updates).toEqual([
      {
        delta: true,
        sgvs: [
          { _id: "e1", type: "sgv", sgv: 120, date: EARLIER, mills: EARLIER, mgdl: 120 },
          { _id: "e2", type: "sgv", sgv: 124, date: AHEAD, mills: AHEAD, mgdl: 124 },
        ],
      },
    ]);
    await server.stop();
  });

  it("receives a reading without the fields of the web app, in the delta and in its category's room", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    const relay = new MessageTranslator(server, "rhys");

    const { client, updates, deltasArrived } = await loopFollow(port, TOKEN);
    const creates: unknown[] = [];
    client.on("create", (payload: unknown) => creates.push(payload));
    relay.handleStorageCreate({
      colName: "entries",
      doc: {
        _id: "e1",
        recordId: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f",
        unsmoothedBehindMgdl: 131,
        type: "sgv",
        sgv: 120,
        date: EARLIER,
      },
    });
    await deltasArrived(1);

    expect(updates).toEqual([
      {
        delta: true,
        sgvs: [{ _id: "e1", type: "sgv", sgv: 120, date: EARLIER, mills: EARLIER, mgdl: 120 }],
      },
    ]);
    expect(creates).toHaveLength(1);
    expect(creates[0]).toMatchObject({ colName: "entries", doc: { _id: "e1", sgv: 120 } });
    expect(creates[0]).not.toHaveProperty("doc.recordId");
    expect(creates[0]).not.toHaveProperty("doc.unsmoothedBehindMgdl");
    await server.stop();
  });

  it("names the collection of a native V4 write that carries no v1 document", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    const relay = new MessageTranslator(server, "rhys");

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    relay.handleStorageCreate({ colName: "care", recordType: "bolus", doc: { id: "b1" } });
    relay.handleStorageCreate({ colName: "device", recordType: "apsSnapshot", doc: { id: "a1" } });
    await deltasArrived(2);

    expect(updates).toEqual([
      { delta: true, treatments: [] },
      { delta: true, devicestatus: null },
    ]);
    await server.stop();
  });

  it("does not receive the web app's dataUpdate, which is not a delta", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    const relay = new MessageTranslator(server, "rhys");
    relay.handleDataUpdate([{ _id: "e1", sgv: 120, date: EARLIER }]);
    relay.handleStorageCreate({
      colName: "entries",
      doc: { _id: "e2", type: "sgv", sgv: 124, date: LATER },
    });
    await deltasArrived(1);

    expect(updates).toEqual([
      {
        delta: true,
        sgvs: [{ _id: "e2", type: "sgv", sgv: 124, date: LATER, mills: LATER, mgdl: 124 }],
      },
    ]);
    await server.stop();
  });

  it.each([
    {
      name: "LoopFollow",
      grant: FULL_GRANT,
      refresh: { sgvs: [], treatments: [], devicestatus: [], profiles: [] },
    },
    {
      name: "LoopFollow",
      grant: { tenantRelay: false, categories: ["glucose", "entries"], historyClamped: false },
      refresh: { sgvs: [] },
    },
    {
      name: "LoopFollow",
      grant: { tenantRelay: false, categories: ["entries", "food"], historyClamped: false },
      refresh: { sgvs: [] },
    },
    { name: "other", grant: FULL_GRANT, refresh: null },
  ])(
    "sends $name the expected updates for $grant.categories on relay recovery",
    async ({ name, grant, refresh }) => {
      admitting(grant);
      const { server, port } = await listening();
      const { client, events, updates, deltasArrived } = await loopFollow(port, TOKEN, {
        client: name,
        secret: TOKEN,
      });
      expect(events).not.toContain("connected");

      const connected = socketEvent(client, "connected");
      server.setRelayState("rhys", true);
      await connected;
      server.setRelayState("rhys", true);
      new MessageTranslator(server, "rhys").handleStorageCreate({
        colName: "entries",
        doc: { _id: "e1", sgv: 120, date: EARLIER },
      });
      await deltasArrived(refresh ? 2 : 1);
      expect(updates).toEqual([
        ...(refresh ? [{ delta: true, ...refresh }] : []),
        { delta: true, sgvs: [{ _id: "e1", sgv: 120, date: EARLIER, mills: EARLIER, mgdl: 120 }] },
      ]);
      expect(events.filter((event) => event === "connected")).toHaveLength(1);
      await server.stop();
    }
  );

  it("closes its transport when the tenant relay is lost, so it polls again", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { client, disconnected } = await loopFollow(port, TOKEN);
    server.setRelayState("rhys", false);
    await disconnected;

    expect(client.connected).toBe(false);
    await server.stop();
  });

  it("stays connected when a relay closes after another took over its tenant", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    const [earlier, current] = [
      new MessageTranslator(server, "rhys"),
      new MessageTranslator(server, "rhys"),
    ];
    earlier.handleRelayState(true);
    current.handleRelayState(true);
    const { client, updates, deltasArrived } = await loopFollow(port, TOKEN);

    earlier.handleRelayState(false);
    current.handleStorageCreate({ colName: "treatments", doc: { _id: "t1", mills: EARLIER } });
    await deltasArrived(1);

    expect(updates).toEqual([{ delta: true, treatments: [{ _id: "t1", mills: EARLIER }] }]);
    expect(client.connected).toBe(true);
    await server.stop();
  });

  it("hears nothing of the relay of another tenant", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("sam", true);
    const waiting = await loopFollow(port, TOKEN);
    const relay = new MessageTranslator(server, "rhys");
    relay.handleStorageCreate({ colName: "treatments", doc: { _id: "t1", mills: EARLIER } });
    await waiting.deltasArrived(1);
    expect(waiting.events).not.toContain("connected");

    relay.handleRelayState(true);
    await waiting.deltasArrived(2);
    server.setRelayState("sam", false);
    relay.handleStorageCreate({ colName: "treatments", doc: { _id: "t2", mills: LATER } });
    await waiting.deltasArrived(3);

    expect(waiting.client.connected).toBe(true);
    await server.stop();
  });

  it("is not told it is connected when it authorizes after the relay was lost", async () => {
    admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    server.setRelayState("rhys", false);

    const { events } = await loopFollow(port, TOKEN);

    expect(events).toContain("ack");
    expect(events).not.toContain("connected");
    await server.stop();
  });

  it("is let in over the third Engine.IO protocol, which LoopFollow speaks", async () => {
    const { server, port } = await listening();

    const response = await fetch(`http://127.0.0.1:${port}/socket.io/?EIO=3&transport=polling`, {
      headers: { "X-Forwarded-Host": "rhys.nocturne.run" },
    });

    expect(response.status).toBe(200);
    expect(await response.text()).toContain('"sid"');
    await server.stop();
  });

  it("is not told a history-clamped credential is connected, and sends it no delta", async () => {
    const READER = "loopfollow-b1b2b3b4b5b6b7b8";
    admitting({ ...FULL_GRANT, historyClamped: true }, undefined, { [READER]: FULL_GRANT });
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { events, updates, authorized, disconnected } = await loopFollow(port, TOKEN);
    const reader = await loopFollow(port, READER);
    new MessageTranslator(server, "rhys").handleStorageCreate({
      colName: "entries",
      doc: { _id: "e1", sgv: 120, date: EARLIER },
    });
    await reader.deltasArrived(1);
    server.disconnectTenant("rhys");
    await disconnected;

    expect(authorized).toEqual(expect.objectContaining({ read: true }));
    expect(events).not.toContain("connected");
    expect(updates).toEqual([]);
    await server.stop();
  });

  it("sends a credential only the deltas of the collections it may read", async () => {
    admitting({ tenantRelay: false, categories: ["entries", "glucose"], historyClamped: false });
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    const relay = new MessageTranslator(server, "rhys");

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    relay.handleStorageCreate({ colName: "treatments", doc: { _id: "t1", mills: EARLIER } });
    relay.handleStorageCreate({
      colName: "entries",
      doc: { _id: "m1", type: "mbg", mbg: 99, date: EARLIER },
    });
    await deltasArrived(1);

    expect(updates).toEqual([
      {
        delta: true,
        mbgs: [{ _id: "m1", type: "mbg", mbg: 99, date: EARLIER, mills: EARLIER, mgdl: 99 }],
      },
    ]);
    await server.stop();
  });

  it("disconnects a query token the API refuses with no ack, and delivers nothing", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({ ok: false, status: 401 }));
    const { server, port } = await listening();
    const client = connectClient(`http://127.0.0.1:${port}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
      query: { token: "loopfollow-ffffffffffffffff" },
    });
    clients.push(client);
    const updates: unknown[] = [];
    client.on("dataUpdate", (payload: unknown) => updates.push(payload));
    const disconnected = socketDisconnected(client);
    await socketEvent(client, "connect_ack");
    const ack = vi.fn();

    client.emit("authorize", { client: "LoopFollow", history: 1 }, ack);
    await disconnected;

    expect(ack).not.toHaveBeenCalled();
    expect(client.connected).toBe(false);
    expect(updates).toEqual([]);
    await server.stop();
  });

  it("acks a credential that may not read everything without the full data, and keeps its deltas", async () => {
    const fetchMock = admitting({
      tenantRelay: false,
      categories: ["entries", "glucose"],
      historyClamped: false,
    });
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { authorized, initialUpdates, updates, deltasArrived } = await loopFollow(port, TOKEN);
    new MessageTranslator(server, "rhys").handleStorageCreate({
      colName: "entries",
      doc: { _id: "e1", type: "sgv", sgv: 120, date: EARLIER },
    });
    await deltasArrived(1);

    expect(authorized).toEqual({ read: false, write: false, write_treatment: false });
    expect(initialUpdates).toEqual([]);
    expect(readOf(fetchMock, "/api/v2/ddata")).toBeUndefined();
    expect(updates).toEqual([
      {
        delta: true,
        sgvs: [{ _id: "e1", type: "sgv", sgv: 120, date: EARLIER, mills: EARLIER, mgdl: 120 }],
      },
    ]);
    await server.stop();
  });

  it("is sent connected, then the full data upstream sends, then the ack", async () => {
    const fetchMock = admitting(FULL_GRANT);
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { events, initialUpdates } = await loopFollow(port, TOKEN);

    expect(initialUpdates).toEqual([DDATA]);
    expect(events.filter((event) => ["connected", "dataUpdate", "ack"].includes(event))).toEqual([
      "connected",
      "dataUpdate",
      "ack",
    ]);
    expect(readOf(fetchMock, "/api/v2/ddata")?.url.searchParams.get("token")).toBe(TOKEN);
    expect(readOf(fetchMock, "/api/v1/status")).toBeUndefined();
    await server.stop();
  });

  it("is sent the full data with its readings and treatments oldest first", async () => {
    const newestFirst = [
      { _id: "b", mills: 2000 },
      { _id: "a", mills: 1000 },
    ];
    admitting(FULL_GRANT, {
      "/api/v2/ddata": { ...DDATA, sgvs: newestFirst, treatments: newestFirst },
    });
    const { server, port } = await listening();

    const { initialUpdates } = await loopFollow(port, TOKEN);

    const oldestFirst = [...newestFirst].reverse();
    expect(initialUpdates).toEqual([{ ...DDATA, sgvs: oldestFirst, treatments: oldestFirst }]);
    await server.stop();
  });

  it("adds the status to the full data when authorize asks for it, without the REST status block for a token", async () => {
    const status = { status: "ok", name: "Nocturne" };
    const fetchMock = admitting(FULL_GRANT, {
      "/api/v2/ddata": DDATA,
      "/api/v1/status": { ...status, authorized: { token: "minted.jwt" } },
    });
    const { server, port } = await listening();

    const { initialUpdates } = await loopFollow(port, TOKEN, { status: true });

    expect(initialUpdates).toEqual([{ ...DDATA, status }]);
    expect(readOf(fetchMock, "/api/v1/status")?.init.headers).toEqual(
      expect.objectContaining({ Accept: "application/json" })
    );
    await server.stop();
  });

  it("sends the full data without a status it cannot read", async () => {
    admitting(FULL_GRANT, { "/api/v2/ddata": DDATA, "/api/v1/status": 503 });
    const { server, port } = await listening();

    const { initialUpdates } = await loopFollow(port, TOKEN, { status: true });

    expect(initialUpdates).toEqual([DDATA]);
    await server.stop();
  });

  it("sends a history-clamped credential the full data its own read returns", async () => {
    admitting({ ...FULL_GRANT, historyClamped: true });
    const { server, port } = await listening();

    const { initialUpdates } = await loopFollow(port, TOKEN);

    expect(initialUpdates).toEqual([DDATA]);
    await server.stop();
  });

  it.each([403, 503])(
    "authorizes without full data when the API answers its read with %i",
    async (status) => {
      admitting(FULL_GRANT, { "/api/v2/ddata": status });
      const { server, port } = await listening();

      const { initialUpdates, authorized } = await loopFollow(port, TOKEN);

      expect(authorized).toEqual(expect.objectContaining({ read: true }));
      expect(initialUpdates).toEqual([]);
      await server.stop();
    }
  );

  it("receives food changes as a delta merged by id", async () => {
    admitting({ ...FULL_GRANT, categories: ["entries", "food"] });
    const { server, port } = await listening();
    server.setRelayState("rhys", true);
    const relay = new MessageTranslator(server, "rhys");

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    relay.handleStorageCreate({ colName: "food", doc: { _id: "f1", name: "Toast", carbs: 15 } });
    relay.handleStorageUpdate({ colName: "food", doc: { _id: "f2", name: "Rice", carbs: 40 } });
    relay.handleStorageDelete({ colName: "food", identifier: "f3", doc: { _id: "f3" } });
    await deltasArrived(1);

    expect(updates).toEqual([
      {
        delta: true,
        food: [
          { _id: "f1", name: "Toast", carbs: 15 },
          { _id: "f2", name: "Rice", carbs: 40, action: "update" },
          { _id: "f3", action: "remove" },
        ],
      },
    ]);
    await server.stop();
  });

  it("receives no food delta without food read", async () => {
    admitting({ ...FULL_GRANT, categories: ["entries"] });
    const { server, port } = await listening();
    server.setRelayState("rhys", true);

    const { updates, deltasArrived } = await loopFollow(port, TOKEN);
    const relay = new MessageTranslator(server, "rhys");
    relay.handleStorageCreate({ colName: "food", doc: { _id: "f1" } });
    relay.handleStorageCreate({
      colName: "entries",
      doc: { _id: "e1", type: "sgv", sgv: 120, date: EARLIER },
    });
    await deltasArrived(1);

    expect(updates).toEqual([
      {
        delta: true,
        sgvs: [{ _id: "e1", type: "sgv", sgv: 120, date: EARLIER, mills: EARLIER, mgdl: 120 }],
      },
    ]);
    await server.stop();
  });
});

describe("SocketIOServer loadRetro", () => {
  const clients: ClientSocket[] = [];
  const TOKEN = "nsclient-a1b2c3d4e5f60718";
  const GRANT = {
    tenantRelay: true,
    categories: ["entries", "devicestatus"],
    historyClamped: false,
  };
  const NOW = Date.UTC(2026, 11, 3, 12);

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  /**
   * Answers the admission with `GRANT` and device status with `devicestatus` (a status alone for a
   * refusal).
   */
  function api(devicestatus: unknown) {
    const fetchMock = vi.fn((url: URL) => {
      const body =
        url.pathname === "/api/v4/me/realtime-admission"
          ? GRANT
          : url.pathname === "/api/v1/devicestatus"
            ? devicestatus
            : 404;
      if (typeof body === "number") return Promise.resolve({ ok: false, status: body });
      return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(body) });
    });
    vi.stubGlobal("fetch", fetchMock);
    return fetchMock;
  }

  function devicestatusRead(fetchMock: ReturnType<typeof api>) {
    const call = fetchMock.mock.calls.find(([url]) => url.pathname === "/api/v1/devicestatus");
    return call && { url: call[0], init: (call as unknown as [URL, RequestInit])[1] };
  }

  async function connected(
    authorize?: Record<string, unknown>,
    apiBaseUrl: string | null = "http://api.internal"
  ) {
    vi.useFakeTimers({ now: NOW, toFake: ["Date"] });
    const http = createServer();
    const server = servingTenant(
      new SocketIOServer(http, {}, "nocturne.run", null, SECRET, apiBaseUrl)
    );
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    const client = connectClient(`http://127.0.0.1:${(http.address() as AddressInfo).port}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
    });
    clients.push(client);
    const retro: unknown[] = [];
    client.on("retroUpdate", (payload: unknown) => retro.push(payload));
    await socketEvent(client, "connect_ack");
    if (authorize) await client.emitWithAck("authorize", authorize);
    return { server, client, retro };
  }

  it("acks success and sends the last 24 hours of device status, oldest first, read with its credential", async () => {
    const fetchMock = api([
      { _id: "d2", created_at: "2026-12-03T11:55:00Z", mills: Date.UTC(2026, 11, 3, 11, 55) },
      { _id: "d1", created_at: "2026-12-03T11:50:00Z", mills: Date.UTC(2026, 11, 3, 11, 50) },
    ]);
    const { server, client, retro } = await connected({ client: "AndroidAPS", token: TOKEN });

    const ack = await client.emitWithAck("loadRetro", { loadedMills: NOW });
    await vi.waitFor(() => expect(retro).toHaveLength(1));

    expect(ack).toEqual({ result: "success" });
    expect(retro).toEqual([
      {
        devicestatus: [
          { _id: "d1", created_at: "2026-12-03T11:50:00Z", mills: Date.UTC(2026, 11, 3, 11, 50) },
          { _id: "d2", created_at: "2026-12-03T11:55:00Z", mills: Date.UTC(2026, 11, 3, 11, 55) },
        ],
      },
    ]);
    const read = devicestatusRead(fetchMock)!;
    expect(read.url.searchParams.get("find[created_at][$gte]")).toBe("2026-12-02T12:00:00.000Z");
    expect(read.url.searchParams.get("token")).toBe(TOKEN);
    expect(read.init).toEqual(expect.objectContaining({ method: "GET" }));
    expect(read.init.headers).toEqual(
      expect.objectContaining({
        "X-Forwarded-Host": "rhys.nocturne.run",
        "Cache-Control": "no-cache, no-store",
        "User-Agent": "Nocturne-Bridge",
      })
    );
    await server.stop();
  });

  it("reads for one loadRetro of a socket at a time", async () => {
    const { server, client } = await connected();
    let underWay = 0;
    let most = 0;
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => {
        most = Math.max(most, ++underWay);
        await new Promise((resolve) => setTimeout(resolve, 5));
        underWay--;
        return { ok: true, status: 200, json: () => Promise.resolve([]) };
      })
    );

    const acks = await Promise.all(
      Array.from({ length: 5 }, () => client.emitWithAck("loadRetro", {}))
    );

    expect(acks).toEqual(Array(5).fill({ result: "success" }));
    expect(most).toBe(1);
    await server.stop();
  });

  it("refuses a loadRetro of a socket that has the most waiting, and takes one again once they are answered", async () => {
    const { server, client } = await connected();
    let answer = () => {};
    const answered = new Promise<void>((resolve) => {
      answer = resolve;
    });
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => {
        await answered;
        return { ok: true, status: 200, json: () => Promise.resolve([]) };
      })
    );

    const waiting = Array.from({ length: MAX_WAITING_RETROS }, () =>
      client.emitWithAck("loadRetro", {})
    );
    expect(await client.emitWithAck("loadRetro", {})).toEqual({ result: "Too many requests" });
    answer();

    expect(await Promise.all(waiting)).toEqual(
      Array(MAX_WAITING_RETROS).fill({ result: "success" })
    );
    expect(await client.emitWithAck("loadRetro", {})).toEqual({ result: "success" });
    await server.stop();
  });

  it("presents an api secret the socket authorized with", async () => {
    const fetchMock = api([]);
    const { server, client } = await connected({ client: "AndroidAPS", secret: "sha1hash" });

    await client.emitWithAck("loadRetro", {});

    expect(devicestatusRead(fetchMock)!.init.headers).toEqual(
      expect.objectContaining({ "api-secret": "sha1hash" })
    );
    await server.stop();
  });

  it("acks Not permitted and sends nothing when the credential may not read device status", async () => {
    api(403);
    const { server, client, retro } = await connected({ client: "AndroidAPS", token: TOKEN });

    const ack = await client.emitWithAck("loadRetro", {});
    const [serverSocket] = server.getIO()!.of("/").sockets.values();
    serverSocket.emit("sentinel");
    await socketEvent(client, "sentinel");

    expect(ack).toEqual({ result: "Not permitted" });
    expect(retro).toEqual([]);
    await server.stop();
  });

  it("reads as an anonymous caller for a socket that has not authorized", async () => {
    const fetchMock = api(401);
    const { server, client } = await connected();

    const ack = await client.emitWithAck("loadRetro", {});

    expect(ack).toEqual({ result: "Not permitted" });
    const read = devicestatusRead(fetchMock)!;
    expect(read.url.searchParams.has("token")).toBe(false);
    expect(read.init.headers).not.toHaveProperty("api-secret");
    expect(read.init.headers).not.toHaveProperty("Authorization");
    await server.stop();
  });

  it("acks Not permitted on a bridge with no API to read from", async () => {
    const fetchMock = api([]);
    const { server, client } = await connected(undefined, null);

    expect(await client.emitWithAck("loadRetro", {})).toEqual({ result: "Not permitted" });
    expect(devicestatusRead(fetchMock)).toBeUndefined();
    await server.stop();
  });

  it.each([
    ["no ack", []],
    ["a last argument that is not a function", [1]],
  ])("sends the device status to a client that sends %s", async (_case, rest) => {
    api([{ _id: "d1", mills: NOW - 60_000 }]);
    const { server, client, retro } = await connected({ client: "AndroidAPS", token: TOKEN });

    client.emit("loadRetro", {}, ...rest);
    await vi.waitFor(() =>
      expect(retro).toEqual([{ devicestatus: [{ _id: "d1", mills: NOW - 60_000 }] }])
    );
    await server.stop();
  });

  it("refuses a client whose last argument is not a function without an unhandled error", async () => {
    api(403);
    const { server, client } = await connected({ client: "AndroidAPS", token: TOKEN });

    client.emit("loadRetro", {}, 1);
    await client.emitWithAck("loadRetro", {});

    expect(client.connected).toBe(true);
    await server.stop();
  });

  it("reads as an anonymous caller for a socket a ticket admitted", async () => {
    const fetchMock = api(401);
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    const callback = vi.fn();

    await server.handleLoadRetro(
      {
        id: "sock1",
        data: { tenantSlug: "rhys", readmission: { kind: "ticket" } },
        emit: vi.fn(),
      } as never,
      callback
    );

    expect(callback).toHaveBeenCalledWith({ result: "Not permitted" });
    const read = devicestatusRead(fetchMock)!;
    expect(read.url.searchParams.has("token")).toBe(false);
    expect(read.init.headers).not.toHaveProperty("api-secret");
    expect(read.init.headers).not.toHaveProperty("Authorization");
  });

  it("acks success with no device status when the API gives no answer", async () => {
    api(503);
    const { server, client, retro } = await connected({ client: "AndroidAPS", token: TOKEN });

    const ack = await client.emitWithAck("loadRetro", {});
    await vi.waitFor(() => expect(retro).toHaveLength(1));

    expect(ack).toEqual({ result: "success" });
    expect(retro).toEqual([{}]);
    await server.stop();
  });
});

describe("SocketIOServer classic writes", () => {
  const clients: ClientSocket[] = [];
  const TOKEN = "nsclient-a1b2c3d4e5f60718";
  const GRANT = {
    tenantRelay: true,
    categories: ["entries", "treatments"],
    historyClamped: false,
    read: true,
    write: true,
    writeTreatment: true,
  };
  const STORED = [
    { _id: "5f0c00000000000000000001", eventType: "Note", created_at: "2026-12-03T12:00:00.000Z" },
  ];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
    vi.unstubAllGlobals();
  });

  /** Answers the admission with `GRANT` and the seam with `seam` (a status alone for a failure). */
  function api(seam: unknown = STORED) {
    const fetchMock = vi.fn((url: URL) => {
      const body =
        url.pathname === "/api/v4/me/realtime-admission"
          ? GRANT
          : url.pathname === "/api/v4/legacy-socket"
            ? seam
            : 404;
      if (typeof body === "number") return Promise.resolve({ ok: false, status: body });
      return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(body) });
    });
    vi.stubGlobal("fetch", fetchMock);
    return fetchMock;
  }

  function seamCall(fetchMock: ReturnType<typeof api>) {
    const call = fetchMock.mock.calls.find(([url]) => url.pathname === "/api/v4/legacy-socket");
    if (!call) return undefined;
    const init = (call as unknown as [URL, RequestInit])[1];
    return { url: call[0], init, body: JSON.parse(String(init.body)) as unknown };
  }

  async function connected(authorize?: Record<string, unknown>) {
    const http = createServer();
    const server = servingTenant(
      new SocketIOServer(http, {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    const client = connectClient(`http://127.0.0.1:${(http.address() as AddressInfo).port}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
    });
    clients.push(client);
    await socketEvent(client, "connect_ack");
    const authorized: unknown = authorize
      ? await client.emitWithAck("authorize", authorize)
      : undefined;
    return { server, client, authorized };
  }

  it("acks write and write_treatment to an uploader the API lets write, as AAPS needs before it uploads", async () => {
    api();
    const { server, authorized } = await connected({ client: "AndroidAPS", secret: "sha1hash" });

    expect(authorized).toEqual({ read: true, write: true, write_treatment: true });
    await server.stop();
  });

  it.each(["dbAdd", "dbUpdate", "dbUpdateUnset", "dbRemove"])(
    "forwards %s to the seam with the socket credential alone and acks its answer",
    async (event) => {
      const fetchMock = api();
      const { server, client } = await connected({ client: "AndroidAPS", secret: "sha1hash" });
      const message = { collection: "treatments", _id: "a", data: { eventType: "Note" } };

      const ack = await client.emitWithAck(event, message);

      expect(ack).toEqual(STORED);
      const call = seamCall(fetchMock)!;
      expect(call.init.method).toBe("POST");
      expect(call.body).toEqual({ event, message, authorized: true });
      expect(call.init.headers).toEqual(
        expect.objectContaining({
          "api-secret": "sha1hash",
          "X-Forwarded-Host": "rhys.nocturne.run",
          "Content-Type": "application/json",
        })
      );
      expect(call.init.headers).not.toHaveProperty("X-Instance-Key");
      expect(call.init.headers).not.toHaveProperty("Authorization");
      expect(call.url.searchParams.has("token")).toBe(false);
      await server.stop();
    }
  );

  it("carries the access token the socket authorized with", async () => {
    const fetchMock = api();
    const { server, client } = await connected({ client: "AndroidAPS", token: TOKEN });

    await client.emitWithAck("dbAdd", { collection: "treatments", data: { eventType: "Note" } });

    const call = seamCall(fetchMock)!;
    expect(call.url.searchParams.get("token")).toBe(TOKEN);
    expect(call.init.headers).not.toHaveProperty("api-secret");
    await server.stop();
  });

  it("forwards a write from a socket that has not authorized as anonymous and not authorized", async () => {
    const fetchMock = api({ result: "Not authorized" });
    const { server, client } = await connected();

    const ack = await client.emitWithAck("dbAdd", { collection: "treatments", data: {} });

    expect(ack).toEqual({ result: "Not authorized" });
    const call = seamCall(fetchMock)!;
    expect(call.body).toEqual(expect.objectContaining({ authorized: false }));
    expect(call.url.searchParams.has("token")).toBe(false);
    expect(call.init.headers).not.toHaveProperty("api-secret");
    await server.stop();
  });

  it("sends a message the client left out as null", async () => {
    const fetchMock = api({ result: "Invalid request" });
    const { server, client } = await connected({ client: "AndroidAPS", secret: "sha1hash" });

    const ack = await client.emitWithAck("dbRemove", undefined);

    expect(ack).toEqual({ result: "Invalid request" });
    expect(seamCall(fetchMock)!.body).toEqual({
      event: "dbRemove",
      message: null,
      authorized: true,
    });
    await server.stop();
  });

  it.each([
    ["dbAdd", []],
    ["dbUpdate", { result: "Unable to process update" }],
    ["dbUpdateUnset", { result: "Unable to process update" }],
    ["dbRemove", { result: "Unable to process removal" }],
  ])("acks %s the failure upstream sends when the API gives no answer", async (event, failure) => {
    api(503);
    const { server, client } = await connected({ client: "AndroidAPS", secret: "sha1hash" });

    const ack = await client.emitWithAck(event, { collection: "treatments", _id: "a", data: {} });

    expect(ack).toEqual(failure);
    await server.stop();
  });

  it("acks the failure, not the body, when the API answers with an error", async () => {
    const fetchMock = vi.fn((url: URL) =>
      Promise.resolve(
        url.pathname === "/api/v4/legacy-socket"
          ? { ok: false, status: 503, json: () => Promise.resolve({ result: "success" }) }
          : { ok: true, status: 200, json: () => Promise.resolve(GRANT) }
      )
    );
    vi.stubGlobal("fetch", fetchMock);
    const { server, client } = await connected({ client: "AndroidAPS", secret: "sha1hash" });

    const ack = await client.emitWithAck("dbUpdate", {
      collection: "treatments",
      _id: "a",
      data: {},
    });

    expect(ack).toEqual({ result: "Unable to process update" });
    await server.stop();
  });

  it("writes a message sent with no callback without failing", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValue({ ok: true, status: 200, json: () => Promise.resolve([]) });
    vi.stubGlobal("fetch", fetchMock);
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );

    await expect(
      server.handleLegacyWrite({ id: "sock1", data: { tenantSlug: "rhys" } } as never, "dbAdd", {
        collection: "treatments",
        data: {},
      })
    ).resolves.toBeUndefined();
    expect(fetchMock).toHaveBeenCalledOnce();
  });

  it("acks the failure when the seam cannot be reached", async () => {
    api();
    const { server, client } = await connected({ client: "AndroidAPS", secret: "sha1hash" });
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new Error("connect ECONNREFUSED")));

    const ack = await client.emitWithAck("dbAdd", { collection: "treatments", data: {} });

    expect(ack).toEqual([]);
    await server.stop();
  });

  it("writes a ticket socket as anonymous, since the bridge holds no credential of its browser", async () => {
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: () => Promise.resolve({ result: "Not permitted" }),
    });
    vi.stubGlobal("fetch", fetchMock);
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    const socket = { id: "sock1", data: { tenantSlug: "rhys", readmission: { kind: "ticket" } } };
    const callback = vi.fn();

    await server.handleLegacyWrite(
      socket as never,
      "dbAdd",
      { collection: "treatments", data: {} },
      callback
    );

    const [url, init] = fetchMock.mock.calls[0] as [URL, RequestInit];
    expect(url.searchParams.has("token")).toBe(false);
    expect(init.headers).not.toHaveProperty("api-secret");
    expect(JSON.parse(String(init.body))).toEqual(expect.objectContaining({ authorized: true }));
    expect(callback).toHaveBeenCalledWith({ result: "Not permitted" });
  });

  it("acks the failure without asking the API for a socket with no tenant", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    const callback = vi.fn();

    await server.handleLegacyWrite(
      { id: "sock1", data: {} } as never,
      "dbRemove",
      { collection: "treatments", _id: "a" },
      callback
    );

    expect(fetchMock).not.toHaveBeenCalled();
    expect(callback).toHaveBeenCalledWith({ result: "Unable to process removal" });
  });
});

describe("SocketIOServer.handleAuthorize", () => {
  function pendingSocket(pendingTenantSlug?: string) {
    return {
      id: "sock1",
      data: { pendingTenantSlug } as Record<string, unknown>,
      join: vi.fn(),
      disconnect: vi.fn(),
    };
  }

  function makeApiServer(apiBaseUrl = "http://api.internal") {
    return servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, apiBaseUrl)
    );
  }

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it("acks a socket its ticket authorized read alone, and acks nothing it was not asked for", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    const socket = { ...pendingSocket(), data: { tenantSlug: "rhys" } as Record<string, unknown> };
    const callback = vi.fn();

    await makeApiServer().handleAuthorize(socket as never, { secret: "sha1hash" }, callback);
    await makeApiServer().handleAuthorize(socket as never, { secret: "sha1hash" });

    expect(callback).toHaveBeenCalledWith({ read: true, write: false, write_treatment: false });
    expect(fetchMock).not.toHaveBeenCalled();
  });

  function admission(body: unknown) {
    return { ok: true, status: 200, json: () => Promise.resolve(body) };
  }

  it("sends no full data to a socket that disconnected while it was read", async () => {
    const socket = { ...pendingSocket("rhys"), connected: true, emit: vi.fn() };
    vi.stubGlobal(
      "fetch",
      vi.fn((url: URL) => {
        if (url.pathname !== "/api/v2/ddata")
          return Promise.resolve(admission({ tenantRelay: true, categories: ["entries"] }));
        socket.connected = false;
        return Promise.resolve(admission({ sgvs: [] }));
      })
    );

    await makeApiServer().handleAuthorize(socket as never, { secret: "sha1hash" }, vi.fn());

    expect(socket.emit).not.toHaveBeenCalledWith("dataUpdate", expect.anything());
  });

  it("joins the tenant room when the API admits the credential to it", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true, read: true }));
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { secret: "sha1hash" }, callback);

    expect(socket.join).toHaveBeenCalledWith("tenant:rhys");
    expect(socket.data.tenantSlug).toBe("rhys");
    expect(callback).toHaveBeenCalledWith(expect.objectContaining({ read: true }));

    // The probe must carry the client's credential scoped to its own tenant, and
    // must NOT carry the bridge's instance key.
    const [url, init] = fetchMock.mock.calls[0];
    expect(String(url)).toBe("http://api.internal/api/v4/me/realtime-admission");
    expect(init.headers["api-secret"]).toBe("sha1hash");
    expect(init.headers["X-Forwarded-Host"]).toBe("rhys.nocturne.run");
    expect(init.headers["X-Instance-Key"]).toBeUndefined();
  });

  it.each([
    ["restricted", { tenantRelay: false }],
    ["silent on the tenant room", {}],
  ])(
    "authorizes a credential the API admission leaves %s without joining it",
    async (_case, body) => {
      vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission(body)));

      const server = makeApiServer();
      const socket = pendingSocket("rhys");
      const callback = vi.fn();

      await server.handleAuthorize(socket as never, { token: "guest-token" }, callback);

      expect(socket.join).not.toHaveBeenCalled();
      expect(socket.disconnect).not.toHaveBeenCalled();
      expect(socket.data.tenantSlug).toBe("rhys");
      expect(callback).toHaveBeenCalledWith({ read: false, write: false, write_treatment: false });
    }
  );

  it.each([
    [
      { read: true, write: true, writeTreatment: true },
      { read: true, write: true, write_treatment: true },
    ],
    [
      { read: false, write: false, writeTreatment: true },
      { read: false, write: false, write_treatment: true },
    ],
    [
      { read: "true", write: 1, writeTreatment: null },
      { read: false, write: false, write_treatment: false },
    ],
  ])("acks the classic permissions the admission %j gives the credential", async (flags, acked) => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true, ...flags })));

    const server = makeApiServer();
    const socket = { ...pendingSocket("rhys"), connected: true, emit: vi.fn() };
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { secret: "sha1hash" }, callback);

    expect(callback).toHaveBeenCalledWith(acked);
  });

  it("answers a second authorize sent before the first was answered from the first", async () => {
    const answers: Array<(value: unknown) => void> = [];
    const fetchMock = vi.fn(
      (_url: URL, _init: unknown) =>
        new Promise((resolve) => {
          answers.push(resolve);
        })
    );
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();
    const first = server.handleAuthorize(socket as never, { token: "wide" });
    const second = server.handleAuthorize(socket as never, { token: "narrow" }, callback);
    await vi.waitFor(() => expect(answers).toHaveLength(1));
    answers[0](admission({ tenantRelay: true, writeTreatment: true }));
    await Promise.all([first, second]);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(socket.data.readmission).toEqual({ kind: "credential", token: "wide" });
    expect(callback).toHaveBeenCalledWith({ read: false, write: false, write_treatment: true });
  });

  it("acks a second authorize with the permissions of the first", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(admission({ tenantRelay: true, writeTreatment: true }))
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });
    await server.handleAuthorize(socket as never, { secret: "sha1hash" }, callback);

    expect(callback).toHaveBeenCalledWith({ read: false, write: false, write_treatment: true });
  });

  it("joins the category rooms the admission grants an unclamped credential", async () => {
    vi.stubGlobal(
      "fetch",
      vi
        .fn()
        .mockResolvedValue(
          admission({ tenantRelay: true, categories: ["entries", "care"], historyClamped: false })
        )
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    expect(socket.join).toHaveBeenCalledWith("tenant:rhys:category:entries");
    expect(socket.join).toHaveBeenCalledWith("tenant:rhys:category:care");
  });

  it.each([
    ["history-clamped", { tenantRelay: true, categories: ["entries"], historyClamped: true }],
    ["silent on the clamp", { tenantRelay: true, categories: ["entries"] }],
  ])("joins no category room for a credential the admission leaves %s", async (_case, body) => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission(body)));

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    expect(socket.join).toHaveBeenCalledWith("tenant:rhys");
    expect(socket.join.mock.calls.some(([room]) => String(room).includes(":category:"))).toBe(
      false
    );
  });

  const SUBJECT = "0a5f2c1e-1111-4222-8333-444455556666";

  it("joins the subject's room when the admission names a subject", async () => {
    vi.stubGlobal(
      "fetch",
      vi
        .fn()
        .mockResolvedValue(
          admission({ tenantRelay: true, subjectId: SUBJECT, notificationKinds: ["general"] })
        )
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys",
      "tenant:rhys:legacy",
      `tenant:rhys:subject:${SUBJECT}:general`,
    ]);
  });

  it("joins no room for a restricted credential that names a subject", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(admission({ tenantRelay: false, subjectId: SUBJECT }))
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { token: "guest-token" });

    expect(socket.data.tenantSlug).toBe("rhys");
    expect(socket.join).not.toHaveBeenCalled();
  });

  it("joins a restricted credential to only the category rooms the admission grants", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        admission({
          tenantRelay: false,
          subjectId: SUBJECT,
          categories: ["entries", "glucose"],
          historyClamped: false,
        })
      )
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { token: "guest-token" });

    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys:category:entries",
      "tenant:rhys:category:glucose",
      "tenant:rhys:legacy:entries",
    ]);
  });

  it("joins no subject room for a subject id not in canonical form", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(admission({ tenantRelay: true, subjectId: SUBJECT.toUpperCase() }))
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys",
      "tenant:rhys:legacy",
    ]);
  });

  it("passes a subject token through as a query parameter", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { token: "phone-a1b2c3d4e5f6g7h8" });

    expect(String(fetchMock.mock.calls[0][0])).toContain("token=phone-a1b2c3d4e5f6g7h8");
    expect(socket.data.tenantSlug).toBe("rhys");
  });

  it("disconnects without joining when the API rejects the credential", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({ ok: false, status: 401 }));

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { secret: "wrong" }, callback);

    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.disconnect).toHaveBeenCalled();
    expect(callback).not.toHaveBeenCalled();
  });

  it("refuses an anonymous authorize the API admission refuses, as it does on a private tenant", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: false, status: 401 });
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { client: "LoopFollow", history: 1 }, callback);

    const [url, init] = fetchMock.mock.calls[0];
    expect(new URL(String(url)).searchParams.has("token")).toBe(false);
    expect(init.headers["api-secret"]).toBeUndefined();
    expect(init.headers["Authorization"]).toBeUndefined();
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.disconnect).toHaveBeenCalled();
    expect(callback).not.toHaveBeenCalled();
  });

  it("grants an anonymous authorize the read the API admission gives it, and no room it does not", async () => {
    vi.stubGlobal(
      "fetch",
      vi
        .fn()
        .mockResolvedValue(admission({ tenantRelay: false, categories: ["entries"], read: true }))
    );

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, {}, callback);

    expect(socket.data.tenantSlug).toBe("rhys");
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();
    expect(callback).toHaveBeenCalledWith(expect.objectContaining({ read: true }));
  });

  it("presents the handshake query token when the authorize payload carries no credential", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    socket.data.handshakeToken = "loopfollow-a1b2c3d4e5f60718";

    await server.handleAuthorize(socket as never, { client: "LoopFollow", history: 1 });

    expect(new URL(String(fetchMock.mock.calls[0][0])).searchParams.get("token")).toBe(
      "loopfollow-a1b2c3d4e5f60718"
    );
    expect(socket.join).toHaveBeenCalledWith("tenant:rhys");
    expect(socket.data.readmission).toEqual({
      kind: "credential",
      token: "loopfollow-a1b2c3d4e5f60718",
    });
  });

  it("presents a secret the API refuses as an api-secret again as an access token", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce({ ok: false, status: 401 })
      .mockResolvedValueOnce(admission({ tenantRelay: true, read: true }));
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(
      socket as never,
      { secret: "loopfollow-a1b2c3d4e5f60718" },
      callback
    );

    const probes = fetchMock.mock.calls.filter(([url]) =>
      String(url).includes("/realtime-admission")
    );
    expect(probes).toHaveLength(2);
    const [url, init] = probes[1];
    expect(new URL(String(url)).searchParams.get("token")).toBe("loopfollow-a1b2c3d4e5f60718");
    expect(init.headers["api-secret"]).toBeUndefined();
    expect(socket.join).toHaveBeenCalledWith("tenant:rhys");
    expect(socket.data.readmission).toEqual({
      kind: "credential",
      token: "loopfollow-a1b2c3d4e5f60718",
    });
    expect(callback).toHaveBeenCalledWith(expect.objectContaining({ read: true }));
  });

  it("presents a secret the API accepts as an api-secret only once", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    const probes = fetchMock.mock.calls.filter(([url]) =>
      String(url).includes("/realtime-admission")
    );
    expect(probes).toHaveLength(1);
    expect(new URL(String(probes[0][0])).searchParams.has("token")).toBe(false);
  });

  it("does not present a secret again while the API gives no answer", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: false, status: 503 });
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket("rhys");

    await server.handleAuthorize(socket as never, { secret: "loopfollow-a1b2c3d4e5f60718" });

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(socket.disconnect).toHaveBeenCalled();
  });

  it("refuses a token the API refuses in both forms", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({ ok: false, status: 401 }));

    const server = makeApiServer();
    const socket = pendingSocket("rhys");
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { secret: "not-a-token" }, callback);

    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.data.tenantSlug).toBeUndefined();
    expect(socket.disconnect).toHaveBeenCalled();
    expect(callback).not.toHaveBeenCalled();
  });

  it("refuses to authorize a socket whose host resolved to no tenant", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket(undefined);

    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    expect(fetchMock).not.toHaveBeenCalled();
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).toHaveBeenCalled();
  });

  it("does not re-probe a socket already authorized by a ticket", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);

    const server = makeApiServer();
    const socket = pendingSocket();
    socket.data.tenantSlug = "rhys";
    const callback = vi.fn();

    await server.handleAuthorize(socket as never, { secret: "sha1hash" }, callback);

    expect(fetchMock).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();
    expect(callback).toHaveBeenCalledWith(expect.objectContaining({ read: true }));
  });
});

describe("SocketIOServer tracker broadcast fan-out", () => {
  async function startedServer() {
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    await server.start();
    return server;
  }

  it("re-emits a trackerUpdate to the tracker room", async () => {
    const server = await startedServer();

    const emitted: { room: string; event: string; payload: unknown }[] = [];
    vi.spyOn(server.getIO()!, "to").mockImplementation(
      (room: string) =>
        ({
          emit: (event: string, payload: unknown) => emitted.push({ room, event, payload }),
        }) as never
    );

    const payload = { action: "create", instance: { id: "tracker-1" } };
    server.broadcastTrackerUpdate(payload, "rhys");

    expect(emitted).toEqual([{ room: "tenant:rhys:trackers", event: "trackerUpdate", payload }]);
    server.getIO()!.close();
  });

  it("re-emits a trackerDefinitionUpdate to the tracker room", async () => {
    const server = await startedServer();

    const emitted: { room: string; event: string; payload: unknown }[] = [];
    vi.spyOn(server.getIO()!, "to").mockImplementation(
      (room: string) =>
        ({
          emit: (event: string, payload: unknown) => emitted.push({ room, event, payload }),
        }) as never
    );

    const payload = { definitionId: "definition-1" };
    server.broadcastTrackerDefinitionUpdate(payload, "rhys");

    expect(emitted).toEqual([
      { room: "tenant:rhys:trackers", event: "trackerDefinitionUpdate", payload },
    ]);
    server.getIO()!.close();
  });

  it("refuses to broadcast a trackerDefinitionUpdate without a tenant slug", async () => {
    const server = await startedServer();
    const toSpy = vi.spyOn(server.getIO()!, "to");

    server.broadcastTrackerDefinitionUpdate({ definitionId: "definition-1" });

    expect(toSpy).not.toHaveBeenCalled();
    server.getIO()!.close();
  });

  it("refuses to broadcast a trackerUpdate without a tenant slug", async () => {
    const server = await startedServer();
    const toSpy = vi.spyOn(server.getIO()!, "to");

    server.broadcastTrackerUpdate({ action: "create", instance: { id: "tracker-1" } });

    expect(toSpy).not.toHaveBeenCalled();
    server.getIO()!.close();
  });
});

describe("SocketIOServer in-app notification fan-out", () => {
  const SUBJECT_A = "0a5f2c1e-1111-4222-8333-444455556666";

  async function startedServer() {
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    await server.start();
    return server;
  }

  it("routes a notification to the recipient's subject room and no other", async () => {
    const server = await startedServer();
    const emitted: { room: string; event: string; payload: unknown }[] = [];
    vi.spyOn(server.getIO()!, "to").mockImplementation(
      (room: string) =>
        ({
          emit: (event: string, payload: unknown) => emitted.push({ room, event, payload }),
        }) as never
    );

    const payload = { id: "notification-1" };
    server.broadcastInAppNotification("notificationCreated", payload, "rhys", SUBJECT_A, "meals");

    // Member B's socket is in rooms of tenant:rhys:subject:B, and a socket of A that reads no meals is not in this one, so it is never a target here.
    expect(emitted).toEqual([
      {
        room: `tenant:rhys:subject:${SUBJECT_A}:meals`,
        event: "notificationCreated",
        payload,
      },
    ]);
    server.getIO()!.close();
  });

  it("drops a relayed notification that names no recipient or no kind", async () => {
    const server = await startedServer();
    const toSpy = vi.spyOn(server.getIO()!, "to");

    server.broadcastInAppNotification("notificationCreated", { id: "notification-1" }, "rhys");
    server.broadcastInAppNotification(
      "notificationCreated",
      { id: "notification-1" },
      "rhys",
      SUBJECT_A
    );

    expect(toSpy).not.toHaveBeenCalled();
    server.getIO()!.close();
  });
});

// ---------------------------------------------------------------------------
// v3 /storage namespace — AAPS / xDrip+ / NightGuard uploaders
// ---------------------------------------------------------------------------

describe("SocketIOServer v3 /storage namespace", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  function makeStorageServer(apiBaseUrl = "http://api.internal") {
    return servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, apiBaseUrl)
    );
  }

  /** A fake socket carrying a pending tenant slug (post-handshake state). */
  function storageSocket(pendingTenantSlug?: string) {
    return {
      id: "storage-1",
      data: { pendingTenantSlug } as Record<string, unknown>,
      join: vi.fn(),
      disconnect: vi.fn(),
    };
  }

  it.each([
    ["entries", "/api/v3/entries"],
    ["treatments", "/api/v3/treatments"],
    ["devicestatus", "/api/v3/devicestatus"],
    ["profile", "/api/v3/profile"],
    ["food", "/api/v3/food"],
    ["foods", "/api/v3/food"],
    ["settings", "/api/v3/settings"],
  ])("joins the %s room only on a token that reads %s", async (collection, endpoint) => {
    const reading = (allowed: (path: string) => boolean) =>
      vi.stubGlobal(
        "fetch",
        vi.fn(async (url: URL) =>
          allowed(url.pathname)
            ? { ok: true, status: 200, headers: new Headers() }
            : { ok: false, status: 403 }
        )
      );
    const subscribe = async () => {
      const socket = storageSocket("rhys");
      await makeStorageServer().handleStorageSubscribe(socket as never, {
        accessToken: "tok",
        collections: [collection],
      });
      return socket.join.mock.calls;
    };

    reading((path) => path === endpoint);
    expect(await subscribe()).toEqual([[`storage:rhys:${collection}`]]);
    reading((path) => path !== endpoint);
    expect(await subscribe()).toEqual([]);
  });

  it("subscribes for the requested collections when the token is valid", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() })
    );
    const server = makeStorageServer();
    const socket = storageSocket("rhys");
    const ack = vi.fn();

    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "aaps-token", collections: ["entries", "devicestatus", "profile"] },
      ack
    );

    expect(ack).toHaveBeenCalledWith({
      success: true,
      collections: ["entries", "devicestatus", "profile"],
    });
    expect(socket.join).toHaveBeenCalledWith("storage:rhys:entries");
    expect(socket.join).toHaveBeenCalledWith("storage:rhys:devicestatus");
    expect(socket.join).toHaveBeenCalledWith("storage:rhys:profile");
    expect(socket.data.tenantSlug).toBe("rhys");
    expect(socket.data.pendingTenantSlug).toBeUndefined();
  });

  it("defaults to all known collections when none are requested", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() })
    );
    const server = makeStorageServer();
    const socket = storageSocket("rhys");
    const ack = vi.fn();

    await server.handleStorageSubscribe(socket as never, { accessToken: "tok" }, ack);

    expect(ack).toHaveBeenCalledWith({
      success: true,
      collections: ["devicestatus", "entries", "profile", "treatments", "food", "settings"],
    });
    expect(socket.join).toHaveBeenCalledTimes(6);
  });

  it.each([
    [["food"], ["food"]],
    [["foods"], ["foods"]],
    [
      ["food", "entries"],
      ["food", "entries"],
    ],
    [["foods", "food"], ["foods"]],
    [["food", "foods"], ["food"]],
  ])("subscribes %j, acks %j and joins only those rooms", async (requested, acked) => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() })
    );
    const server = makeStorageServer();
    const socket = storageSocket("rhys");
    const ack = vi.fn();

    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "tok", collections: requested },
      ack
    );

    expect(ack).toHaveBeenCalledWith({ success: true, collections: acked });
    expect(socket.join.mock.calls.map(([room]) => room)).toEqual(
      acked.map((name) => `storage:rhys:${name}`)
    );
  });

  it("authorises food against the food read endpoint", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: false, status: 403 });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeStorageServer();
    const socket = storageSocket("rhys");

    await server.handleStorageSubscribe(socket as never, {
      accessToken: "tok",
      collections: ["food"],
    });

    expect(String(fetchMock.mock.calls[0][0])).toContain("/api/v3/food");
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("filters out unknown collection names", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() })
    );
    const server = makeStorageServer();
    const socket = storageSocket("rhys");

    await server.handleStorageSubscribe(socket as never, {
      accessToken: "tok",
      collections: ["entries", "bogus", "<script>"],
    });

    expect(socket.join).toHaveBeenCalledTimes(1);
    expect(socket.join).toHaveBeenCalledWith("storage:rhys:entries");
  });

  it.each([
    ["does not know the token", 401, "Missing or bad accessToken"],
    ["refuses the token every collection", 403, "Unauthorized to receive any collection"],
  ])(
    "disconnects when the API %s, so subscribe is not a credential-guessing oracle",
    async (_case, status, message) => {
      vi.stubGlobal("fetch", vi.fn().mockResolvedValue({ ok: false, status }));
      const server = makeStorageServer();
      const socket = storageSocket("rhys");
      const ack = vi.fn();

      await server.handleStorageSubscribe(
        socket as never,
        { accessToken: "wrong", collections: ["entries"] },
        ack
      );

      expect(ack).toHaveBeenCalledWith({ success: false, message });
      expect(socket.join).not.toHaveBeenCalled();
      expect(socket.disconnect).toHaveBeenCalledWith(true);
      expect(socket.data.tenantSlug).toBeUndefined();
    }
  );

  it("disconnects when no accessToken is supplied", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    const server = makeStorageServer();
    const socket = storageSocket("rhys");
    const ack = vi.fn();

    await server.handleStorageSubscribe(socket as never, { collections: ["entries"] }, ack);

    expect(fetchMock).not.toHaveBeenCalled();
    expect(ack).toHaveBeenCalledWith({ success: false, message: "Missing or bad accessToken" });
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("disconnects when the host resolved to no tenant", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    const server = makeStorageServer();
    const socket = storageSocket(undefined);
    const ack = vi.fn();

    await server.handleStorageSubscribe(socket as never, { accessToken: "tok" }, ack);

    expect(fetchMock).not.toHaveBeenCalled();
    expect(ack).toHaveBeenCalledWith({ success: false, message: "no resolvable tenant" });
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it.each([[[]], [["bogus"]], [[7]]])(
    "refuses a subscribe for the collections %j",
    async (collections) => {
      const fetchMock = vi
        .fn()
        .mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
      vi.stubGlobal("fetch", fetchMock);
      const server = makeStorageServer();
      const socket = storageSocket("rhys");
      const ack = vi.fn();

      await server.handleStorageSubscribe(
        socket as never,
        { accessToken: "tok", collections },
        ack
      );

      expect(fetchMock).not.toHaveBeenCalled();
      expect(ack).toHaveBeenCalledWith({
        success: false,
        message: "Unauthorized to receive any collection",
      });
      expect(socket.disconnect).toHaveBeenCalledWith(true);
    }
  );

  it("adds the collections of a later subscribe to those of the first", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() })
    );
    const server = makeStorageServer();
    const socket = { ...storageSocket("rhys"), leave: vi.fn() };
    const ack = vi.fn();

    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "tok", collections: ["food"] },
      ack
    );
    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "tok", collections: ["entries"] },
      ack
    );

    expect(ack.mock.calls).toEqual([
      [{ success: true, collections: ["food"] }],
      [{ success: true, collections: ["entries"] }],
    ]);
    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "storage:rhys:food",
      "storage:rhys:entries",
    ]);
    expect(socket.leave).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("keeps a socket that subscribes to a collection under its other spelling in one room", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() })
    );
    const server = makeStorageServer();
    const socket = { ...storageSocket("rhys"), leave: vi.fn() };

    await server.handleStorageSubscribe(socket as never, {
      accessToken: "tok",
      collections: ["food"],
    });
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "tok",
      collections: ["foods"],
    });

    expect(socket.join).toHaveBeenLastCalledWith("storage:rhys:foods");
    expect(socket.leave.mock.calls).toEqual([["storage:rhys:food"]]);
    expect([
      ...(socket.data.readmission as { collections: Map<string, unknown> }).collections.keys(),
    ]).toEqual(["foods"]);
  });

  it("probes each collection against its own v3 endpoint, not a single blanket probe", async () => {
    // entries is authorized, treatments is not. Only entries should be joined.
    const fetchMock = vi.fn().mockImplementation((url: URL | string) => {
      const s = String(url);
      if (s.includes("/api/v3/entries"))
        return Promise.resolve({ ok: true, status: 200, headers: new Headers() });
      return Promise.resolve({ ok: false, status: 403 });
    });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeStorageServer();
    const socket = storageSocket("rhys");
    const ack = vi.fn();

    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "tok", collections: ["entries", "treatments"] },
      ack
    );

    // Only the authorized collection appears in the ack and room join.
    expect(ack).toHaveBeenCalledWith({ success: true, collections: ["entries"] });
    expect(socket.join).toHaveBeenCalledTimes(1);
    expect(socket.join).toHaveBeenCalledWith("storage:rhys:entries");
    // Both endpoints were probed — per-collection auth, not blanket.
    expect(fetchMock).toHaveBeenCalledTimes(2);
    const probedPaths = fetchMock.mock.calls.map(([u]) => String(u));
    expect(probedPaths.some((p) => p.includes("/api/v3/entries"))).toBe(true);
    expect(probedPaths.some((p) => p.includes("/api/v3/treatments"))).toBe(true);
  });

  it("probes the requested collections concurrently", async () => {
    const answers: Array<(response: unknown) => void> = [];
    const fetchMock = vi
      .fn()
      .mockImplementation(() => new Promise((resolve) => answers.push(resolve)));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeStorageServer();
    const socket = storageSocket("rhys");
    const ack = vi.fn();

    const subscribing = server.handleStorageSubscribe(
      socket as never,
      { accessToken: "aaps-token", collections: ["entries", "treatments", "devicestatus"] },
      ack
    );
    await vi.waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(3));
    for (const answer of answers) answer({ ok: true, status: 200, headers: new Headers() });
    await subscribing;

    expect(ack).toHaveBeenCalledWith({
      success: true,
      collections: ["entries", "treatments", "devicestatus"],
    });
  });

  it("probes the v3 endpoint with a Bearer token scoped to the tenant", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeStorageServer();
    const socket = storageSocket("rhys");

    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps-token",
      collections: ["entries"],
    });

    const [url, init] = fetchMock.mock.calls[0];
    expect(String(url)).toContain("/api/v3/entries");
    expect([...new URL(String(url)).searchParams]).toEqual([["limit", "1"]]);
    expect(init.headers["Authorization"]).toBe("Bearer aaps-token");
    expect(init.headers["X-Forwarded-Host"]).toBe("rhys.nocturne.run");
    // The bridge must NOT use its instance key to authorize the client.
    expect(init.headers["X-Instance-Key"]).toBeUndefined();
    expect(init.headers["X-Instance-Service"]).toBeUndefined();
  });
});

describe("SocketIOServer storage category fan-out", () => {
  const clients: ClientSocket[] = [];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
  });

  async function listening() {
    const http = createServer();
    const server = servingTenant(new SocketIOServer(http, {}, "nocturne.run", null, SECRET));
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    return { server, port: (http.address() as AddressInfo).port };
  }

  /** A browser socket admitted with `ticket`, recording every data event it receives. */
  async function browser(port: number, ticket: RealtimeGrant) {
    const client = connectClient(`http://127.0.0.1:${port}`, {
      transports: ["websocket"],
      extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
      auth: { token: signHandshakeTicket(SECRET, "rhys.nocturne.run", TENANT_ID, ticket) },
    });
    clients.push(client);
    const received: { event: string; payload: unknown }[] = [];
    client.onAny((event: string, payload: unknown) => {
      if (event !== "connect_ack") received.push({ event, payload });
    });
    await socketEvent(client, "connect_ack");
    return received;
  }

  const status = { status: "ok" };

  /**
   * Waits until the socket's latest event is `payload`: it has then received everything emitted to
   * it before.
   */
  const latestIs = (
    received: { event: string; payload: unknown }[],
    event: string,
    payload: unknown
  ) => vi.waitFor(() => expect(received.at(-1)).toEqual({ event, payload }));

  const bolus = { colName: "care", recordType: "bolus", doc: { id: "b1", insulin: 2 } };

  it("delivers a v4 care event to a member granted care and not to one without it", async () => {
    const { server, port } = await listening();
    try {
      const treatmentsReader = await browser(
        port,
        grant(true, { categories: ["entries", "care"] })
      );
      const glucoseOnly = await browser(port, grant(true, { categories: ["entries", "glucose"] }));

      server.broadcastStorageEvent("create", bolus, "rhys");
      server.broadcastAnnouncement(status, "rhys");

      await latestIs(glucoseOnly, "announcement", status);
      expect(glucoseOnly).toEqual([{ event: "announcement", payload: status }]);
      await latestIs(treatmentsReader, "announcement", status);
      expect(treatmentsReader).toEqual([
        { event: "create", payload: bolus },
        { event: "announcement", payload: status },
      ]);
    } finally {
      await server.stop();
    }
  });

  it.each(["create", "update"] as const)(
    "withholds a %s flagged beyond the clock-skew bound from the web app and sends the rest as before",
    async (eventType) => {
      const { server, port } = await listening();
      try {
        const member = await browser(port, grant(true, { categories: ["entries"] }));
        const credible = { colName: "entries", doc: { sgv: 120 } };

        server.broadcastStorageEvent(
          eventType,
          { colName: "entries", beyondClockSkew: true, doc: { sgv: 300 } },
          "rhys"
        );
        server.broadcastStorageEvent(eventType, credible, "rhys");

        await latestIs(member, eventType, credible);
        expect(member).toEqual([{ event: eventType, payload: credible }]);
      } finally {
        await server.stop();
      }
    }
  );

  it.each(["create", "update", "delete"] as const)(
    "keeps a %s that AAPS is not told of from /storage alone",
    async (eventType) => {
      const { server, port } = await listening();
      try {
        const member = await browser(port, grant(true, { categories: ["treatments"] }));
        const emitted: unknown[] = [];
        vi.spyOn(server.getIO()!.of("/storage"), "to").mockReturnValue({
          emit: (_event: string, payload: unknown) => emitted.push(payload),
        } as never);
        const event = { colName: "treatments", identifier: "t1", doc: { _id: "t1", insulin: 2 } };

        server.broadcastStorageEvent(eventType, { ...event, withheldFromV3: true }, "rhys");

        await latestIs(member, eventType, event);
        expect(member).toEqual([{ event: eventType, payload: event }]);
        expect(emitted).toEqual([]);

        server.broadcastStorageEvent(eventType, event, "rhys");

        expect(emitted).toEqual([event]);
      } finally {
        await server.stop();
      }
    }
  );

  it("sends the web app the id of the record behind a reading, and its unsmoothed value", async () => {
    const { server, port } = await listening();
    try {
      const member = await browser(port, grant(true, { categories: ["entries"] }));
      const event = {
        colName: "entries",
        doc: {
          _id: "e1",
          recordId: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f",
          sgv: 120,
          unsmoothedBehindMgdl: 131,
        },
      };

      server.broadcastStorageEvent("create", event, "rhys");

      await latestIs(member, "create", event);
      expect(member).toEqual([{ event: "create", payload: event }]);
    } finally {
      await server.stop();
    }
  });

  /**
   * Every event the bridge relays to a tenant, storage events of each category and the tenant-wide
   * ones.
   */
  function broadcastEverything(server: SocketIOServer) {
    server.broadcastStorageEvent("create", bolus, "rhys");
    server.broadcastStorageEvent("create", { colName: "treatments", doc: { _id: "t1" } }, "rhys");
    server.broadcastStorageEvent("create", { colName: "devicestatus", doc: { _id: "d1" } }, "rhys");
    server.broadcastStorageEvent(
      "create",
      { colName: "device", recordType: "apsSnapshot", doc: { id: "a1" } },
      "rhys"
    );
    server.broadcastStorageEvent("create", { colName: "profiles", doc: { _id: "p1" } }, "rhys");
    server.broadcastDataUpdate({ data: [{ sgv: 120 }] }, "rhys");
    server.broadcastTrackerUpdate({ id: "tr1" }, "rhys");
    server.broadcastTrackerDefinitionUpdate({ id: "td1" }, "rhys");
    server.broadcastAnnouncement({ title: "hi" }, "rhys");
    server.broadcastAlarm("alarm", { level: 1 } as never, "rhys");
    server.broadcastNotification({ title: "n" }, "rhys");
    server.broadcastSyncProgress({ step: 1 }, "rhys");
    server.broadcastConfigChanged({ key: "k" }, "rhys");
  }

  it("delivers a guest holding only glucose read its live glucose events and nothing else", async () => {
    const { server, port } = await listening();
    try {
      const guest = await browser(port, grant(false, { categories: ["entries", "glucose"] }));
      const entry = { colName: "entries", doc: { sgv: 120 } };
      const sensorGlucose = {
        colName: "glucose",
        recordType: "sensorGlucose",
        doc: { id: "g1", mgdl: 120 },
      };

      broadcastEverything(server);
      server.broadcastStorageEvent("create", entry, "rhys");
      server.broadcastStorageEvent("update", sensorGlucose, "rhys");

      await latestIs(guest, "update", sensorGlucose);
      expect(guest).toEqual([
        { event: "create", payload: entry },
        { event: "update", payload: sensorGlucose },
      ]);
    } finally {
      await server.stop();
    }
  });

  it("delivers a member every tenant-wide event and only its granted categories, as before", async () => {
    const { server, port } = await listening();
    try {
      const member = await browser(
        port,
        grant(true, { categories: ["entries", "care"], trackers: true, connectors: true })
      );
      const guest = await browser(
        port,
        grant(false, { categories: ["entries", "care"], trackers: true, connectors: true })
      );

      broadcastEverything(server);
      const closing = { colName: "care", recordType: "bolus", doc: { id: "b2", insulin: 1 } };
      server.broadcastStorageEvent("create", closing, "rhys");

      const tenantWide = [
        "dataUpdate",
        "trackerUpdate",
        "trackerDefinitionUpdate",
        "announcement",
        "alarm",
        "notification",
        "syncProgress",
        "configChanged",
      ];
      await latestIs(member, "create", closing);
      await latestIs(guest, "create", closing);
      expect(member.map(({ event }) => event).sort()).toEqual(
        [...tenantWide, "create", "create"].sort()
      );
      expect(member.find(({ event }) => event === "create")?.payload).toEqual(bolus);
      expect(guest).toEqual([
        { event: "create", payload: bolus },
        { event: "create", payload: closing },
      ]);
    } finally {
      await server.stop();
    }
  });

  it("delivers tracker updates only to the sockets granted them, clamped or not", async () => {
    const { server, port } = await listening();
    try {
      const without = await browser(port, grant(true));
      const clamped = await browser(port, grant(true, { trackers: true, historyClamped: true }));

      server.broadcastTrackerUpdate({ id: "tr1" }, "rhys");
      server.broadcastTrackerDefinitionUpdate({ id: "td1" }, "rhys");
      server.broadcastAnnouncement(status, "rhys");

      await latestIs(without, "announcement", status);
      await latestIs(clamped, "announcement", status);
      expect(without.map(({ event }) => event)).toEqual(["announcement"]);
      expect(clamped.map(({ event }) => event)).toEqual([
        "trackerUpdate",
        "trackerDefinitionUpdate",
        "announcement",
      ]);
    } finally {
      await server.stop();
    }
  });

  it("delivers connector updates only to the sockets granted them", async () => {
    const { server, port } = await listening();
    try {
      const without = await browser(port, grant(true, { trackers: true }));
      const reader = await browser(port, grant(true, { connectors: true }));

      server.broadcastSyncProgress({ connectorId: "c1" }, "rhys");
      server.broadcastConfigChanged({ connectorName: "c1" }, "rhys");
      server.broadcastAnnouncement(status, "rhys");

      await latestIs(without, "announcement", status);
      await latestIs(reader, "announcement", status);
      expect(without.map(({ event }) => event)).toEqual(["announcement"]);
      expect(reader.map(({ event }) => event)).toEqual([
        "syncProgress",
        "configChanged",
        "announcement",
      ]);
    } finally {
      await server.stop();
    }
  });

  it("delivers no storage event to a history-clamped socket, whatever its grant names", async () => {
    const { server, port } = await listening();
    try {
      const clampedGuest = await browser(
        port,
        grant(false, { categories: ["entries", "care"], historyClamped: true })
      );
      const clamped = await browser(
        port,
        grant(true, { categories: ["entries", "care"], historyClamped: true })
      );
      const [guestSocket] = server.getIO()!.of("/").sockets.values();

      server.broadcastStorageEvent("create", bolus, "rhys");
      server.broadcastStorageEvent("create", { colName: "entries", doc: { sgv: 120 } }, "rhys");
      server.broadcastAnnouncement(status, "rhys");
      guestSocket.emit("sentinel", status);

      await latestIs(clamped, "announcement", status);
      await latestIs(clampedGuest, "sentinel", status);
      expect(clamped).toEqual([{ event: "announcement", payload: status }]);
      expect(clampedGuest).toEqual([{ event: "sentinel", payload: status }]);
    } finally {
      await server.stop();
    }
  });

  it("delivers a legacy or v4 event only to the sockets granted its category", async () => {
    const { server, port } = await listening();
    try {
      const glucoseOnly = await browser(port, grant(true, { categories: ["entries"] }));
      const entry = { colName: "entries", doc: { sgv: 120 } };

      server.broadcastStorageEvent("create", { colName: "treatments", doc: { _id: "t1" } }, "rhys");
      server.broadcastStorageEvent(
        "create",
        { colName: "device", recordType: "apsSnapshot", doc: { id: "a1" } },
        "rhys"
      );
      server.broadcastStorageEvent("create", entry, "rhys");

      await latestIs(glucoseOnly, "create", entry);
      expect(glucoseOnly).toHaveLength(1);
    } finally {
      await server.stop();
    }
  });

  it("delivers an event naming no category to no browser socket", async () => {
    const { server, port } = await listening();
    try {
      const member = await browser(port, grant(true, { categories: ["entries", "care"] }));

      server.broadcastStorageEvent("create", { doc: { id: "x" } }, "rhys");
      server.broadcastAnnouncement(status, "rhys");

      await latestIs(member, "announcement", status);
      expect(member).toEqual([{ event: "announcement", payload: status }]);
    } finally {
      await server.stop();
    }
  });

  /**
   * An `/overview` socket admitted with a ticket naming `tenantIds`, recording every event it
   * receives.
   */
  async function overviewBrowser(port: number, tenantIds: string[]) {
    const client = connectClient(`http://127.0.0.1:${port}/overview`, {
      transports: ["websocket"],
      extraHeaders: { "X-Forwarded-Host": "nocturne.run" },
      auth: {
        token: signOverviewTicket(SECRET, "nocturne.run", {
          subjectId: OVERVIEW_SUBJECT,
          tenantIds,
        }),
      },
    });
    clients.push(client);
    const received: { event: string; payload: unknown }[] = [];
    client.onAny((event: string, payload: unknown) => received.push({ event, payload }));
    await socketEvent(client, "connect");
    return received;
  }

  it("delivers an overview socket the ping of a tenant its ticket names and no other event", async () => {
    const { server, port } = await listening();
    try {
      const overview = await overviewBrowser(port, [TENANT_ID]);

      broadcastEverything(server);
      server.broadcastInAppNotification(
        "notificationCreated",
        { id: "n1" },
        "rhys",
        OVERVIEW_SUBJECT,
        "general"
      );
      server.broadcastToAlarmNamespace("urgent_alarm", { level: 2 }, "rhys");
      server.broadcastToAlarmNamespace("clear_alarm", { clear: true }, "rhys");
      for (const relayEvent of Object.values(overviewPingingRelays)) {
        relayEvent(new MessageTranslator(server, "sam", OTHER_TENANT_ID));
      }
      server.broadcastOverviewUpdate(TENANT_ID);

      await vi.waitFor(() => expect(overview).toHaveLength(1));
      expect(overview).toEqual([{ event: "overviewUpdate", payload: { tenantId: TENANT_ID } }]);
    } finally {
      await server.stop();
    }
  });

  it.each(Object.entries(overviewPingingRelays))(
    "pings the overview once for a relayed %s, and only the followers of its tenant",
    async (_event, relayEvent) => {
      const { server, port } = await listening();
      try {
        const follower = await overviewBrowser(port, [TENANT_ID]);
        const otherFollower = await overviewBrowser(port, [OTHER_TENANT_ID]);

        relayEvent(new MessageTranslator(server, "rhys", TENANT_ID));
        server.broadcastOverviewUpdate(OTHER_TENANT_ID);

        await latestIs(otherFollower, "overviewUpdate", { tenantId: OTHER_TENANT_ID });
        await latestIs(follower, "overviewUpdate", { tenantId: TENANT_ID });
        expect(follower).toHaveLength(1);
        expect(otherFollower).toHaveLength(1);
      } finally {
        await server.stop();
      }
    }
  );

  it("pings the overview for each data change a tenant relays, and no tenant socket hears the ping", async () => {
    const { server, port } = await listening();
    try {
      const member = await browser(
        port,
        grant(true, { subjectId: OVERVIEW_SUBJECT, categories: ["entries"], connectors: true })
      );
      const overview = await overviewBrowser(port, [TENANT_ID, OTHER_TENANT_ID]);
      const relay = new MessageTranslator(server, "rhys", TENANT_ID);

      relay.handleDataUpdate([{ _id: "e1", sgv: 120, date: 1000 }]);
      relay.handleStorageCreate({ colName: "entries", doc: { _id: "e1", sgv: 120 } });
      relay.handleStorageUpdate({ colName: "entries", doc: { _id: "e1", sgv: 121 } });
      relay.handleStorageDelete({ colName: "entries", doc: { _id: "e1" } });
      relay.handleStorageCreate({ colName: "settings", doc: { _id: "s1" } });
      relay.handleConfigChanged(status);
      server.broadcastOverviewUpdate(OTHER_TENANT_ID);

      await latestIs(overview, "overviewUpdate", { tenantId: OTHER_TENANT_ID });
      await vi.waitFor(() => expect(member.map(({ event }) => event)).toContain("configChanged"));
      const pings = overview.slice(0, -1);
      expect(
        pings.every(
          ({ event, payload }) =>
            event === "overviewUpdate" &&
            JSON.stringify(payload) === JSON.stringify({ tenantId: TENANT_ID })
        )
      ).toBe(true);
      expect(pings).toHaveLength(4);
      expect(member.map(({ event }) => event)).not.toContain("overviewUpdate");
    } finally {
      await server.stop();
    }
  });
});

describe("SocketIOServer v3 /storage broadcast fan-out", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  /**
   * Build a started server with a real socket.io Namespace so we can assert on the actual emit
   * target and payload via the BroadcastingWildcard.
   */
  async function startedServer() {
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    await server.start();
    return server;
  }

  it("fans a create event out to the /storage collection room", async () => {
    const server = await startedServer();
    const storageNsp = server.getIO()!.of("/storage");
    const toSpy = vi.spyOn(storageNsp, "to");

    server.broadcastStorageEvent(
      "create",
      { colName: "entries", doc: { srvModified: 123 } },
      "rhys"
    );

    expect(toSpy).toHaveBeenCalledWith("storage:rhys:entries");
    server.getIO()!.close();
  });

  it("amends the payload colName to the v3-client spelling (profiles -> profile)", async () => {
    const server = await startedServer();
    const storageNsp = server.getIO()!.of("/storage");

    // The fan-out calls storageNsp.to(room).emit(event, payload). Capture the
    // payload by stubbing .to() to return a recording fake.
    const emitted: { event: string; payload: unknown }[] = [];
    vi.spyOn(storageNsp, "to").mockReturnValue({
      emit: (event: string, payload: unknown) => emitted.push({ event, payload }),
    } as never);

    server.broadcastStorageEvent(
      "update",
      { colName: "profiles", doc: { srvModified: 1 } },
      "rhys"
    );

    expect(emitted).toHaveLength(1);
    expect(emitted[0].event).toBe("update");
    expect((emitted[0].payload as { colName: string }).colName).toBe("profile");
    server.getIO()!.close();
  });

  it.each(["food", "foods"])(
    "delivers a %s broadcast to each spelling room under that spelling",
    async (broadcast) => {
      const server = await startedServer();
      const storageNsp = server.getIO()!.of("/storage");

      const emitted: { room: string; payload: { colName: string } }[] = [];
      vi.spyOn(storageNsp, "to").mockImplementation(((room: string) => ({
        emit: (_event: string, payload: { colName: string }) => emitted.push({ room, payload }),
      })) as never);

      server.broadcastStorageEvent("create", { colName: broadcast, doc: {} }, "rhys");

      expect(emitted).toEqual([
        { room: "storage:rhys:food", payload: { colName: "food", doc: {} } },
        { room: "storage:rhys:foods", payload: { colName: "foods", doc: {} } },
      ]);
      server.getIO()!.close();
    }
  );

  it("fans a flagged event out to /storage without the flag", async () => {
    const server = await startedServer();
    const storageNsp = server.getIO()!.of("/storage");

    const emitted: unknown[] = [];
    vi.spyOn(storageNsp, "to").mockReturnValue({
      emit: (_event: string, payload: unknown) => emitted.push(payload),
    } as never);

    server.broadcastStorageEvent(
      "create",
      { colName: "entries", beyondClockSkew: true, doc: { sgv: 300 } },
      "rhys"
    );

    expect(emitted).toEqual([{ colName: "entries", doc: { sgv: 300 } }]);
    server.getIO()!.close();
  });

  it.each(
    (["create", "update", "delete"] as const).flatMap((eventType) => [
      { eventType, field: { recordId: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f" } },
      { eventType, field: { unsmoothedBehindMgdl: 131 } },
    ])
  )(
    "fans a $eventType out to /storage without a field of the web app: $field",
    async ({ eventType, field }) => {
      const server = await startedServer();
      const storageNsp = server.getIO()!.of("/storage");

      const emitted: unknown[] = [];
      vi.spyOn(storageNsp, "to").mockReturnValue({
        emit: (_event: string, payload: unknown) => emitted.push(payload),
      } as never);
      const event = {
        colName: "entries",
        doc: { ...field, sgv: 120 },
      };

      server.broadcastStorageEvent(eventType, event, "rhys");

      expect(emitted).toEqual([{ colName: "entries", doc: { sgv: 120 } }]);
      expect(event.doc).toMatchObject(field);
      server.getIO()!.close();
    }
  );

  it("does not fan out to /storage without a tenant slug", async () => {
    const server = await startedServer();
    const storageNsp = server.getIO()!.of("/storage");
    const toSpy = vi.spyOn(storageNsp, "to");

    // No tenant slug → emitTarget returns null → early return before fan-out.
    server.broadcastStorageEvent("create", { colName: "entries", doc: {} });

    expect(toSpy).not.toHaveBeenCalled();
    server.getIO()!.close();
  });
});

// ---------------------------------------------------------------------------
// v3 /alarm namespace
// ---------------------------------------------------------------------------

describe("SocketIOServer v3 /alarm namespace", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  function makeAlarmServer(apiBaseUrl = "http://api.internal") {
    return servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, apiBaseUrl)
    );
  }

  function alarmSocket(pendingTenantSlug?: string) {
    return {
      id: "alarm-1",
      data: { pendingTenantSlug } as Record<string, unknown>,
      join: vi.fn(),
      leave: vi.fn(),
      disconnect: vi.fn(),
    };
  }

  function admission(body: unknown) {
    return { ok: true, status: 200, json: () => Promise.resolve(body) };
  }

  it("subscribes and joins when the API admits the token to the tenant relay", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true })));
    const server = makeAlarmServer();
    const socket = alarmSocket("rhys");
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "tok" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: true, message: "Subscribed for alarms" });
    expect(socket.join).toHaveBeenCalledWith("alarm:rhys");
    expect(socket.data.tenantSlug).toBe("rhys");
  });

  it.each([
    ["reads treatments", { categories: ["entries", "treatments"], historyClamped: false }, true],
    ["reads no treatments", { categories: ["entries"], historyClamped: false }, false],
    ["reads only the last day", { categories: ["treatments"], historyClamped: true }, false],
  ])(
    "sends a subscriber that %s the announcements written as treatments: %o",
    async (_case, body, hears) => {
      vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true, ...body })));
      const socket = alarmSocket("rhys");

      await makeAlarmServer().handleAlarmSubscribe(socket as never, { accessToken: "tok" });

      expect(socket.join.mock.calls.some(([room]) => room === "alarm:rhys:treatments")).toBe(hears);
    }
  );

  it("sends a socket that subscribes after an alarm was raised the alarm still sounding", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true })));
    const server = makeAlarmServer();
    const sounding = {
      level: 2,
      title: "Urgent low",
      group: "0192a3b4-0000-7000-8000-000000000001",
    };
    const currentAlarm = vi.fn().mockResolvedValue({ event: "urgent_alarm", alarm: sounding });
    server.currentAlarm = currentAlarm;
    const socket = { ...alarmSocket("rhys"), emit: vi.fn() };
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps" }, ack);

    expect(currentAlarm).toHaveBeenCalledExactlyOnceWith("rhys");
    expect(socket.emit).toHaveBeenCalledExactlyOnceWith("urgent_alarm", sounding);
    expect(ack.mock.invocationCallOrder[0]).toBeLessThan(socket.emit.mock.invocationCallOrder[0]);
  });

  it.each([
    ["nothing sounds", () => Promise.resolve(null)],
    ["the API cannot say", () => Promise.reject(new Error("AlarmHub down"))],
  ])("sends a new subscriber no alarm when %s", async (_case, currentAlarm) => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true })));
    const server = makeAlarmServer();
    server.currentAlarm = currentAlarm;
    const socket = { ...alarmSocket("rhys"), emit: vi.fn() };
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: true, message: "Subscribed for alarms" });
    expect(socket.emit).not.toHaveBeenCalled();
  });

  it("asks for no alarm for a socket it refuses", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: false })));
    const server = makeAlarmServer();
    const currentAlarm = vi.fn().mockResolvedValue(null);
    server.currentAlarm = currentAlarm;

    await server.handleAlarmSubscribe(alarmSocket("rhys") as never, { accessToken: "guest" });

    expect(currentAlarm).not.toHaveBeenCalled();
  });

  it("denies a restricted credential the API will not admit to the tenant relay", async () => {
    // An AAPS guest-style token can read entries, but it holds single
    // categories and must not receive the tenant's alarms.
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: false })));
    const server = makeAlarmServer();
    const socket = alarmSocket("rhys");
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "restricted" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: false, message: "Missing or bad accessToken" });
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).toHaveBeenCalledWith(true);
    expect(socket.data.tenantSlug).toBeUndefined();
  });

  it("denies when the admission probe throws", async () => {
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new Error("network down")));
    const server = makeAlarmServer();
    const socket = alarmSocket("rhys");
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "tok" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: false, message: "Missing or bad accessToken" });
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("probes the admission endpoint with a Bearer token, never the entries endpoint", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeAlarmServer();
    const socket = alarmSocket("rhys");

    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps-token" });

    const [url, init] = fetchMock.mock.calls[0];
    expect(String(url)).toBe("http://api.internal/api/v4/me/realtime-admission");
    expect(String(url)).not.toContain("/api/v3/entries");
    expect(init.headers["Authorization"]).toBe("Bearer aaps-token");
    expect(init.headers["X-Forwarded-Host"]).toBe("rhys.nocturne.run");
    // The bridge must NOT use its instance key to authorize the client.
    expect(init.headers["X-Instance-Key"]).toBeUndefined();
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("disconnects on auth failure so subscribe is not a credential-guessing oracle", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({ ok: false, status: 401 }));
    const server = makeAlarmServer();
    const socket = alarmSocket("rhys");
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "wrong" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: false, message: "Missing or bad accessToken" });
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  const refusedProbe = { ok: false, status: 401 };

  /** The credential each admission probe carried. */
  function probedWith(fetchMock: ReturnType<typeof vi.fn>) {
    return fetchMock.mock.calls.map(([url, init]) => ({
      secret: init.headers["api-secret"],
      bearer: init.headers["Authorization"],
      token: new URL(String(url)).searchParams.get("token") ?? undefined,
    }));
  }

  it.each([
    ["API secret", { secret: "sha1" }, [{ secret: "sha1" }]],
    ["JWT", { jwtToken: "jwt" }, [{ bearer: "Bearer jwt" }]],
    [
      "JWT beside the text null as its secret",
      { secret: "null", jwtToken: "jwt" },
      [{ bearer: "Bearer jwt" }],
    ],
  ])(
    "subscribes a web client with its %s and says what it may do",
    async (_case, payload, probes) => {
      const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true, mayAck: true }));
      vi.stubGlobal("fetch", fetchMock);
      const server = makeAlarmServer();
      const socket = alarmSocket("rhys");
      const ack = vi.fn();

      await server.handleAlarmSubscribe(socket as never, payload, ack);

      expect(ack).toHaveBeenCalledWith({
        success: true,
        message: "Subscribed for alarms",
        read: true,
        ack: true,
      });
      expect(socket.join).toHaveBeenCalledWith("alarm:rhys");
      expect(probedWith(fetchMock)).toEqual(
        probes.map((probe) => ({
          secret: undefined,
          bearer: undefined,
          token: undefined,
          ...probe,
        }))
      );
    }
  );

  it("says that a web client may not silence alarms when its admission does not let it", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true })));
    const ack = vi.fn();

    await makeAlarmServer().handleAlarmSubscribe(
      alarmSocket("rhys") as never,
      { secret: "sha1" },
      ack
    );

    expect(ack).toHaveBeenCalledWith({
      success: true,
      message: "Subscribed for alarms",
      read: true,
      ack: false,
    });
  });

  it("tries a refused secret, then the JWT, then the secret as an access token", async () => {
    const fetchMock = vi.fn().mockResolvedValue(refusedProbe);
    vi.stubGlobal("fetch", fetchMock);
    const socket = alarmSocket("rhys");
    const ack = vi.fn();

    await makeAlarmServer().handleAlarmSubscribe(
      socket as never,
      { secret: "s", jwtToken: "j" },
      ack
    );

    expect(probedWith(fetchMock)).toEqual([
      { secret: "s", bearer: undefined, token: undefined },
      { secret: undefined, bearer: "Bearer j", token: undefined },
      { secret: undefined, bearer: undefined, token: "s" },
    ]);
    expect(ack).toHaveBeenCalledWith({ success: false, message: "Missing or bad accessToken" });
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("subscribes a socket again on its new credential, and does not sound the alarm twice", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true, mayAck: false }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeAlarmServer();
    server.currentAlarm = vi.fn().mockResolvedValue({ event: "alarm", alarm: { level: 1 } });
    const socket = { ...alarmSocket("rhys"), emit: vi.fn() };
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "old" });
    fetchMock.mockResolvedValue(admission({ tenantRelay: true, mayAck: true }));
    await server.handleAlarmSubscribe(socket as never, { accessToken: "new" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: true, message: "Subscribed for alarms" });
    expect(socket.data.mayAck).toBe(true);
    expect(socket.emit).toHaveBeenCalledTimes(1);
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it.each([[{}], [{ secret: null }], [{ secret: "null" }], [undefined]])(
    "disconnects a subscribe that presents no credential: %j",
    async (payload) => {
      const fetchMock = vi.fn();
      vi.stubGlobal("fetch", fetchMock);
      const server = makeAlarmServer();
      const socket = alarmSocket("rhys");
      const ack = vi.fn();

      await server.handleAlarmSubscribe(socket as never, payload, ack);

      expect(fetchMock).not.toHaveBeenCalled();
      expect(ack).toHaveBeenCalledWith({ success: false, message: "Missing or bad accessToken" });
      expect(socket.disconnect).toHaveBeenCalledWith(true);
    }
  );

  it("disconnects when the host resolved to no tenant", async () => {
    const server = makeAlarmServer();
    const socket = alarmSocket(undefined);
    const ack = vi.fn();

    await server.handleAlarmSubscribe(socket as never, { accessToken: "tok" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: false, message: "no resolvable tenant" });
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("forwards an ack from a subscriber whose credential may silence alarms, naming the subscriber", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        admission({
          tenantRelay: true,
          mayAck: true,
          subjectId: "00000000-0000-4000-8000-000000000001",
          grantId: "00000000-0000-4000-8000-000000000002",
        })
      )
    );
    const server = makeAlarmServer();
    const onAlarmAck = vi.fn();
    server.onAlarmAck = onAlarmAck;
    const socket = alarmSocket("rhys");
    await server.handleAlarmSubscribe(socket as never, { accessToken: "caregiver" });

    server.handleAlarmAck(socket as never, 2, "excursion-id", "1800000");

    expect(onAlarmAck).toHaveBeenCalledExactlyOnceWith("rhys", 2, "excursion-id", 1800000, {
      subjectId: "00000000-0000-4000-8000-000000000001",
      grantId: "00000000-0000-4000-8000-000000000002",
    });
  });

  it.each([
    [2, { toString: 1, valueOf: 1 }, 60000, [2, "", 60000]],
    [{ valueOf: 1 }, "excursion-id", { toString: 1, valueOf: 1 }, [0, "excursion-id", 0]],
    [null, null, undefined, [0, "", 0]],
    ["1", 7, "x", [1, "7", 0]],
  ])(
    "reads an ack of level %j, group %j and silence time %j by its plain values alone",
    async (level, group, time, read) => {
      vi.stubGlobal(
        "fetch",
        vi.fn().mockResolvedValue(admission({ tenantRelay: true, mayAck: true }))
      );
      const server = makeAlarmServer();
      const onAlarmAck = vi.fn();
      server.onAlarmAck = onAlarmAck;
      const socket = alarmSocket("rhys");
      await server.handleAlarmSubscribe(socket as never, { accessToken: "caregiver" });

      server.handleAlarmAck(socket as never, level, group, time);

      expect(onAlarmAck).toHaveBeenCalledExactlyOnceWith("rhys", ...read, expect.anything());
    }
  );

  it("forwards an ack from a subscriber whose credential names no member and no grant, naming no one", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(admission({ tenantRelay: true, mayAck: true }))
    );
    const server = makeAlarmServer();
    const onAlarmAck = vi.fn();
    server.onAlarmAck = onAlarmAck;
    const socket = alarmSocket("rhys");
    await server.handleAlarmSubscribe(socket as never, { accessToken: "legacy-token" });

    server.handleAlarmAck(socket as never, 2, "excursion-id", 1800000);

    expect(onAlarmAck).toHaveBeenCalledExactlyOnceWith("rhys", 2, "excursion-id", 1800000, {
      subjectId: undefined,
      grantId: undefined,
    });
  });

  it.each([
    ["says it may not", { tenantRelay: true, mayAck: false }],
    ["does not say", { tenantRelay: true }],
  ])("drops an ack from a subscriber whose admission %s silence alarms", async (_case, body) => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission(body)));
    const server = makeAlarmServer();
    const onAlarmAck = vi.fn();
    server.onAlarmAck = onAlarmAck;
    const socket = alarmSocket("rhys");
    await server.handleAlarmSubscribe(socket as never, { accessToken: "follower" });

    server.handleAlarmAck(socket as never, 2, "excursion-id", 1800000);

    expect(onAlarmAck).not.toHaveBeenCalled();
  });
});

describe("SocketIOServer v3 /alarm broadcast fan-out", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  async function startedServer() {
    const server = servingTenant(
      new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
    );
    await server.start();
    return server;
  }

  function relayTo(server: SocketIOServer) {
    const io = server.getIO()!;
    const tenantEmit = vi.fn();
    const alarmEmit = vi.fn();
    const tenantTo = vi.spyOn(io, "to").mockReturnValue({ emit: tenantEmit } as never);
    const alarmTo = vi.spyOn(io.of("/alarm"), "to").mockReturnValue({ emit: alarmEmit } as never);
    const expectRooms = () => {
      expect(tenantTo).toHaveBeenCalledExactlyOnceWith("tenant:rhys");
      expect(alarmTo).toHaveBeenCalledExactlyOnceWith("alarm:rhys");
    };
    return {
      translator: new MessageTranslator(server, "rhys"),
      tenantEmit,
      alarmEmit,
      expectRooms,
    };
  }

  const urgentNotification = {
    level: 2,
    title: "Urgent High",
    message: "BG 15.1",
    group: "default",
    plugin: "simplealarms",
    timestamp: 1700000000000,
    clear: false,
  };

  it("relays an urgent notification as urgent_alarm with its numeric level on both namespaces", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit, expectRooms } = relayTo(server);

    translator.handleAlarm("urgent_alarm", urgentNotification);

    for (const emit of [tenantEmit, alarmEmit]) {
      expect(emit).toHaveBeenCalledExactlyOnceWith(
        "urgent_alarm",
        expect.objectContaining({ level: 2, title: "Urgent High", group: "default" })
      );
    }
    expectRooms();
    server.getIO()!.close();
  });

  it("relays a warn notification as alarm with its numeric level on both namespaces", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit, expectRooms } = relayTo(server);

    translator.handleAlarm("alarm", { ...urgentNotification, level: 1, title: "Warning High" });

    for (const emit of [tenantEmit, alarmEmit]) {
      expect(emit).toHaveBeenCalledExactlyOnceWith(
        "alarm",
        expect.objectContaining({ level: 1, title: "Warning High" })
      );
    }
    expectRooms();
    server.getIO()!.close();
  });

  it("gives a level-less alarm the numeric level of the event it arrived on", async () => {
    const server = await startedServer();
    const { translator, tenantEmit } = relayTo(server);

    translator.handleAlarm("urgent_alarm", { title: "No level" });
    translator.handleAlarm("alarm", { title: "No level" });

    expect(tenantEmit).toHaveBeenNthCalledWith(
      1,
      "urgent_alarm",
      expect.objectContaining({ level: 2 })
    );
    expect(tenantEmit).toHaveBeenNthCalledWith(2, "alarm", expect.objectContaining({ level: 1 }));
    server.getIO()!.close();
  });

  const engineAlarm = {
    level: 2,
    title: "Urgent low",
    message: "BG Now: 3.0 mmol/L",
    group: "0192a3b4-0000-7000-8000-000000000001",
    plugin: "threshold",
    eventName: "threshold",
    timestamp: 1700000000000,
    clear: false,
  };

  it("relays an engine alarm to /alarm only, never the web tenant room", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit } = relayTo(server);

    translator.handleEngineAlarm("urgent_alarm", engineAlarm);
    translator.handleEngineAlarm("alarm", { ...engineAlarm, level: 1 });

    expect(alarmEmit).toHaveBeenNthCalledWith(
      1,
      "urgent_alarm",
      expect.objectContaining(engineAlarm)
    );
    expect(alarmEmit).toHaveBeenNthCalledWith(
      2,
      "alarm",
      expect.objectContaining({ level: 1, group: engineAlarm.group })
    );
    expect(tenantEmit).not.toHaveBeenCalled();
    server.getIO()!.close();
  });

  it("relays an announcement written as a treatment only to the /alarm sockets that may read treatments", async () => {
    const server = await startedServer();
    const io = server.getIO()!;
    const emit = vi.fn();
    const tenantTo = vi.spyOn(io, "to");
    const alarmTo = vi.spyOn(io.of("/alarm"), "to").mockReturnValue({ emit } as never);
    const announcement = {
      level: 0,
      title: "Announcement",
      message: "Pod expired",
      group: "Announcement",
      isAnnouncement: true,
    };

    new MessageTranslator(server, "rhys").handleTreatmentAnnouncement(announcement);

    expect(alarmTo).toHaveBeenCalledExactlyOnceWith("alarm:rhys:treatments");
    expect(emit).toHaveBeenCalledExactlyOnceWith("announcement", announcement);
    expect(tenantTo).not.toHaveBeenCalled();
    io.close();
  });

  it("relays the all-clear of the overlay to the web tenant room only, never /alarm", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit } = relayTo(server);
    const clear = { clear: true, title: "All Clear", group: "default" };

    translator.handleOverlayClearAlarm(clear);

    expect(tenantEmit).toHaveBeenCalledExactlyOnceWith("clear_alarm", clear);
    expect(alarmEmit).not.toHaveBeenCalled();
    server.getIO()!.close();
  });

  it("relays an engine all-clear to /alarm only, never the web tenant room", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit } = relayTo(server);
    const clear = { clear: true, title: "All Clear", level: 0, group: "default" };

    translator.handleEngineClearAlarm(clear);

    expect(alarmEmit).toHaveBeenCalledExactlyOnceWith("clear_alarm", clear);
    expect(tenantEmit).not.toHaveBeenCalled();
    server.getIO()!.close();
  });

  it("relays clear_alarm with the clearing notification on both namespaces", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit, expectRooms } = relayTo(server);
    const clear = {
      clear: true,
      title: "Alarm Cleared - default",
      message: "Level 2 alarm has been acknowledged and cleared",
      group: "default",
      level: 2,
    };

    translator.handleClearAlarm(clear);

    expect(tenantEmit).toHaveBeenCalledExactlyOnceWith("clear_alarm", clear);
    expect(alarmEmit).toHaveBeenCalledExactlyOnceWith("clear_alarm", clear);
    expectRooms();
    server.getIO()!.close();
  });

  const apiAnnouncement = {
    level: 0,
    title: "Sensor change",
    message: "Change the sensor",
    group: "default",
    plugin: "announcement",
    timestamp: 1700000000000,
    isAnnouncement: true,
  };

  it("relays an announcement with its numeric level to the tenant room and /alarm", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, alarmEmit, expectRooms } = relayTo(server);

    translator.handleAnnouncement(apiAnnouncement);

    for (const emit of [tenantEmit, alarmEmit]) {
      expect(emit).toHaveBeenCalledExactlyOnceWith(
        "announcement",
        expect.objectContaining({ level: 0, title: "Sensor change", isAnnouncement: true })
      );
    }
    expectRooms();
    server.getIO()!.close();
  });

  it("relays a notification with its numeric level to /alarm", async () => {
    const server = await startedServer();
    const { translator, alarmEmit } = relayTo(server);

    translator.handleNotification({ ...apiAnnouncement, level: 1, isAnnouncement: false });

    expect(alarmEmit).toHaveBeenCalledExactlyOnceWith(
      "notification",
      expect.objectContaining({ level: 1, title: "Sensor change", group: "default" })
    );
    server.getIO()!.close();
  });

  it("keeps relaying a notification to the tenant room", async () => {
    const server = await startedServer();
    const { translator, tenantEmit, expectRooms } = relayTo(server);

    translator.handleNotification({ ...apiAnnouncement, level: 1, isAnnouncement: false });

    expect(tenantEmit).toHaveBeenCalledExactlyOnceWith(
      "notification",
      expect.objectContaining({ level: 1, title: "Sensor change" })
    );
    expectRooms();
    server.getIO()!.close();
  });
});

describe("a v3 subscribe whose last argument is not a function", () => {
  const clients: ClientSocket[] = [];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
    vi.unstubAllGlobals();
  });

  it.each(["/storage", "/alarm"])(
    "is refused on %s without an unhandled error",
    async (namespace) => {
      vi.stubGlobal("fetch", vi.fn());
      const http = createServer();
      const server = servingTenant(
        new SocketIOServer(http, {}, "nocturne.run", null, SECRET, "http://api.internal")
      );
      await server.start();
      try {
        await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
        const client = connectClient(
          `http://127.0.0.1:${(http.address() as AddressInfo).port}${namespace}`,
          {
            transports: ["websocket"],
            reconnection: false,
            extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
          }
        );
        clients.push(client);
        await socketEvent(client, "connect");
        const disconnected = socketEvent(client, "disconnect");

        client.emit("subscribe", {}, 1);

        expect((await disconnected).args[0]).toBe("io server disconnect");
      } finally {
        await server.stop();
      }
    }
  );
});

describe.each([
  ["share host", "abc123.share.nocturne.run", "share_realtime_unsupported"],
  ["wrapped host", "wrapped.nocturne.run", WRAPPED_REALTIME_UNSUPPORTED],
])("a %s handshake", (_kind, host, refusalCode) => {
  const clients: ClientSocket[] = [];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
    vi.unstubAllGlobals();
  });

  it.each(["/", "/storage", "/alarm"])(
    "is refused on %s before any tenant list read or API probe",
    { timeout: HANDSHAKE_CASE_TIMEOUT_MS },
    async (namespace) => {
      const fetchMock = vi.fn();
      vi.stubGlobal("fetch", fetchMock);
      const http = createServer();
      const server = new SocketIOServer(
        http,
        {},
        "nocturne.run",
        null,
        SECRET,
        "http://api.internal"
      );
      const isCurrentTenant = vi.fn(async () => true);
      const holdsTenantNow = vi.fn(() => true);
      const onApexUnresolved = vi.fn(async () => {});
      const onTenantAdmitted = vi.fn();
      server.isCurrentTenant = isCurrentTenant;
      server.holdsTenantNow = holdsTenantNow;
      server.onApexUnresolved = onApexUnresolved;
      server.onTenantAdmitted = onTenantAdmitted;
      await server.start();
      try {
        await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
        const port = (http.address() as AddressInfo).port;

        for (const auth of [
          {},
          { token: signHandshakeTicket(SECRET, host, TENANT_ID, grant(true)) },
        ]) {
          const client = connectClient(`http://127.0.0.1:${port}${namespace}`, {
            transports: ["websocket"],
            reconnection: false,
            extraHeaders: { "X-Forwarded-Host": host },
            auth,
          });
          clients.push(client);

          expect(await refusal(client)).toBe(refusalCode);
        }
        expect(isCurrentTenant).not.toHaveBeenCalled();
        expect(holdsTenantNow).not.toHaveBeenCalled();
        expect(onApexUnresolved).not.toHaveBeenCalled();
        expect(onTenantAdmitted).not.toHaveBeenCalled();
        expect(fetchMock).not.toHaveBeenCalled();
      } finally {
        await server.stop();
      }
    }
  );
});

describe("a client on a port an earlier client connected to", () => {
  const clients: ClientSocket[] = [];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
  });

  async function serverOn(port: number) {
    const http = createServer();
    const server = new SocketIOServer(http, {}, "nocturne.run", null, SECRET);
    await server.start();
    await new Promise<void>((resolve) => http.listen(port, "127.0.0.1", resolve));
    return { server, port: (http.address() as AddressInfo).port };
  }

  it("sends its own host, not the host of the earlier client", async () => {
    const first = await serverOn(0);
    const earlier = connectClient(`http://127.0.0.1:${first.port}/`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": "rhys.nocturne.run" },
    });
    clients.push(earlier);
    await socketEvent(earlier, "connect", "connect_error");
    earlier.disconnect();
    await first.server.stop();

    const second = await serverOn(first.port);
    try {
      const client = connectClient(`http://127.0.0.1:${second.port}/storage`, {
        transports: ["websocket"],
        reconnection: false,
        extraHeaders: { "X-Forwarded-Host": "abc123.share.nocturne.run" },
      });
      clients.push(client);

      expect(await refusal(client)).toBe(SHARE_REALTIME_UNSUPPORTED);
    } finally {
      await second.server.stop();
    }
  });
});

describe("SocketIOServer /overview namespace", () => {
  const clients: ClientSocket[] = [];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
  });

  async function listening() {
    const http = createServer();
    const server = servingTenant(new SocketIOServer(http, {}, "nocturne.run", null, SECRET));
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    return { server, port: (http.address() as AddressInfo).port };
  }

  function overviewTicket(tenantIds: string[], host = "nocturne.run") {
    return signOverviewTicket(SECRET, host, { subjectId: OVERVIEW_SUBJECT, tenantIds });
  }

  function open(port: number, namespace: string, token: string, host = "nocturne.run") {
    const client = connectClient(`http://127.0.0.1:${port}${namespace}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": host },
      auth: { token },
    });
    clients.push(client);
    return client;
  }

  const connected = (client: ClientSocket) => socketEvent(client, "connect");

  /** The rooms the server holds the one `/overview` socket in, without its own. */
  function overviewRooms(server: SocketIOServer): string[] {
    const [socket] = server.getIO()!.of("/overview").sockets.values();
    return [...socket.rooms].filter((room) => room !== socket.id).sort();
  }

  it("joins exactly one overview room per tenant its ticket names, and no tenant, subject or category room", async () => {
    const { server, port } = await listening();
    try {
      await connected(open(port, "/overview", overviewTicket([TENANT_ID, OTHER_TENANT_ID])));

      expect(overviewRooms(server)).toEqual(
        [`overview:${TENANT_ID}`, `overview:${OTHER_TENANT_ID}`].sort()
      );
    } finally {
      await server.stop();
    }
  });

  it("serves the apex while the apex resolves to no tenant", async () => {
    const { server, port } = await listening();
    const onApexUnresolved = vi.fn(async () => {});
    server.onApexUnresolved = onApexUnresolved;
    try {
      await connected(open(port, "/overview", overviewTicket([TENANT_ID])));

      expect(onApexUnresolved).not.toHaveBeenCalled();
    } finally {
      await server.stop();
    }
  });

  it("refuses a handshake with no ticket", async () => {
    const { server, port } = await listening();
    try {
      expect(await refusal(open(port, "/overview", ""))).toBe("unauthorized");
    } finally {
      await server.stop();
    }
  });

  it("refuses an overview ticket minted for another host", async () => {
    const { server, port } = await listening();
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID], "rhys.nocturne.run"));

      expect(await refusal(client)).toBe("unauthorized");
    } finally {
      await server.stop();
    }
  });

  it("refuses a share host before reading its ticket", async () => {
    const { server, port } = await listening();
    try {
      const host = "abc123.share.nocturne.run";
      const client = open(port, "/overview", overviewTicket([TENANT_ID], host), host);

      expect(await refusal(client)).toBe(SHARE_REALTIME_UNSUPPORTED);
    } finally {
      await server.stop();
    }
  });

  it("refuses the wrapped host before reading its ticket", async () => {
    const { server, port } = await listening();
    try {
      const host = "wrapped.nocturne.run";
      const client = open(port, "/overview", overviewTicket([TENANT_ID], host), host);

      expect(await refusal(client)).toBe(WRAPPED_REALTIME_UNSUPPORTED);
    } finally {
      await server.stop();
    }
  });

  it("refuses a tenant ticket presented on /overview", async () => {
    const { server, port } = await listening();
    try {
      const host = "rhys.nocturne.run";
      const client = open(
        port,
        "/overview",
        signHandshakeTicket(SECRET, host, TENANT_ID, grant(true)),
        host
      );

      expect(await refusal(client)).toBe("unauthorized");
    } finally {
      await server.stop();
    }
  });

  it("refuses an overview ticket presented on the tenant namespace", async () => {
    const { server, port } = await listening();
    try {
      const host = "rhys.nocturne.run";
      const client = open(port, "/", overviewTicket([TENANT_ID], host), host);

      expect(await refusal(client)).toBe("unauthorized");
    } finally {
      await server.stop();
    }
  });

  it("does not let a socket join a room by asking for it", async () => {
    const { server, port } = await listening();
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID]));
      const received: { event: string; payload: unknown }[] = [];
      client.onAny((event: string, payload: unknown) => received.push({ event, payload }));
      await connected(client);

      const [serverSocket] = server.getIO()!.of("/overview").sockets.values();
      const subscribed = new Promise<void>((resolve) =>
        serverSocket.onAny((event) => event === "subscribe" && resolve())
      );
      client.emit("join", `overview:${OTHER_TENANT_ID}`);
      client.emit("subscribe", { tenantIds: [OTHER_TENANT_ID] });
      await subscribed;
      server.broadcastOverviewUpdate(OTHER_TENANT_ID);
      server.broadcastOverviewUpdate(TENANT_ID);

      await vi.waitFor(() =>
        expect(received.at(-1)).toEqual({
          event: "overviewUpdate",
          payload: { tenantId: TENANT_ID },
        })
      );
      expect(received).toHaveLength(1);
      expect(overviewRooms(server)).toEqual([`overview:${TENANT_ID}`]);
    } finally {
      await server.stop();
    }
  });

  it("moves the socket onto the tenants of its fresh ticket, leaving those it no longer names", async () => {
    const { server, port } = await listening();
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID, OTHER_TENANT_ID]));
      await connected(client);
      const third = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1d";
      client.on("realtime_ticket", (ack: (reply: unknown) => void) =>
        ack({ token: overviewTicket([third]) })
      );

      const [socket] = server.getIO()!.of("/overview").sockets.values();
      await server.readmit(socket);

      expect(overviewRooms(server)).toEqual([`overview:${third}`]);
    } finally {
      await server.stop();
    }
  });

  it("closes a socket whose browser is refused a fresh ticket", async () => {
    const { server, port } = await listening();
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID]));
      await connected(client);
      client.on("realtime_ticket", (ack: (reply: unknown) => void) =>
        ack({ token: null, denied: true })
      );
      const closed = socketDisconnected(client);

      const [socket] = server.getIO()!.of("/overview").sockets.values();
      await server.readmit(socket);

      await closed;
    } finally {
      await server.stop();
    }
  });

  it("closes a socket whose fresh ticket is a tenant ticket", async () => {
    const { server, port } = await listening();
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID]));
      await connected(client);
      client.on("realtime_ticket", (ack: (reply: unknown) => void) =>
        ack({ token: signHandshakeTicket(SECRET, "nocturne.run", TENANT_ID, grant(true)) })
      );
      const closed = socketDisconnected(client);

      const [socket] = server.getIO()!.of("/overview").sockets.values();
      await server.readmit(socket);

      await closed;
    } finally {
      await server.stop();
    }
  });

  it("asks for the tenant list again with the tenants its ticket names", async () => {
    const { server, port } = await listening();
    const admitted: string[][] = [];
    server.onOverviewAdmitted = (ids) => admitted.push(ids);
    try {
      await connected(open(port, "/overview", overviewTicket([TENANT_ID, OTHER_TENANT_ID])));

      expect(admitted).toEqual([[TENANT_ID, OTHER_TENANT_ID].sort()]);
    } finally {
      await server.stop();
    }
  });

  it("asks for the tenant list again with the tenants of a fresh ticket", async () => {
    const { server, port } = await listening();
    const admitted: string[][] = [];
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID]));
      await connected(client);
      server.onOverviewAdmitted = (ids) => admitted.push(ids);
      client.on("realtime_ticket", (ack: (reply: unknown) => void) =>
        ack({ token: overviewTicket([OTHER_TENANT_ID]) })
      );

      const [socket] = server.getIO()!.of("/overview").sockets.values();
      await server.readmit(socket);

      expect(admitted).toEqual([[OTHER_TENANT_ID]]);
    } finally {
      await server.stop();
    }
  });

  it("closes a socket whose fresh ticket names another subject", async () => {
    const { server, port } = await listening();
    try {
      const client = open(port, "/overview", overviewTicket([TENANT_ID]));
      await connected(client);
      const otherSubject = signOverviewTicket(SECRET, "nocturne.run", {
        subjectId: "0b5f2c1e-1111-4222-8333-444455556666",
        tenantIds: [TENANT_ID],
      });
      client.on("realtime_ticket", (ack: (reply: unknown) => void) => ack({ token: otherSubject }));
      const closed = socketDisconnected(client);

      const [socket] = server.getIO()!.of("/overview").sockets.values();
      await server.readmit(socket);

      await closed;
    } finally {
      await server.stop();
    }
  });
});

describe("overviewReads", () => {
  it.each([
    "entries",
    "glucose",
    "treatments",
    "care",
    "profiles",
    "therapy",
    "devicestatus",
    "device",
  ])("reads a change to %s", (colName) => {
    expect(overviewReads({ colName })).toBe(true);
  });

  it.each([["settings"], ["food"], [undefined]])("does not read a change to %s", (colName) => {
    expect(overviewReads({ colName })).toBe(false);
  });
});
