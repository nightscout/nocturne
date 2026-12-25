import { describe, it, expect, afterEach, vi } from "vitest";
import type { WebSocketConfig } from "./types";

type Handler = (...args: unknown[]) => void;

/**
 * Stand-in for the Socket.IO socket, driven by the test. `connect` is fired by hand so a handshake
 * can be replayed with and without a ticket — the bridge admits both, which is exactly what the
 * client has to tell apart.
 */
class FakeSocket {
  handlers = new Map<string, Handler>();
  connected = false;
  id = "fake-socket";
  disconnectCalls = 0;
  connectCalls = 0;

  constructor(public options: { auth: (cb: (data: unknown) => void) => void }) {}

  on(event: string, handler: Handler) {
    this.handlers.set(event, handler);
    return this;
  }

  disconnect() {
    this.disconnectCalls++;
    this.connected = false;
    this.handlers.get("disconnect")?.("io client disconnect");
    return this;
  }

  connect() {
    this.connectCalls++;
    void this.handshake();
    return this;
  }

  emit() {
    return this;
  }

  /** Run the handshake the way Socket.IO does: resolve `auth`, then connect. */
  async handshake(): Promise<void> {
    await this.sendHandshake();
    this.fireConnect();
  }

  /**
   * Resolve `auth` for one attempt without delivering the server's acceptance. Socket.IO calls
   * `auth` on every engine reopen without waiting for the previous call to settle, so attempts have
   * to be drivable separately.
   */
  sendHandshake(): Promise<void> {
    return new Promise<void>((resolve) => this.options.auth(() => resolve()));
  }

  /**
   * The server accepting the handshake, which arrives a round trip after the CONNECT packet was
   * sent.
   */
  fireConnect(): void {
    this.connected = true;
    this.handlers.get("connect")?.();
  }

  /**
   * The bridge rejecting the handshake outright, as it does for an invalid ticket or an
   * unresolvable tenant.
   */
  async rejectHandshake(message: string): Promise<void> {
    await new Promise<void>((resolve) => this.options.auth(() => resolve()));
    this.handlers.get("connect_error")?.(new Error(message));
  }
}

let lastSocket: FakeSocket | null = null;
let lastUrl: string | null = null;

vi.mock("socket.io-client", () => ({
  io: (url: string, options: { auth: (cb: (data: unknown) => void) => void }) => {
    lastUrl = url;
    lastSocket = new FakeSocket(options);
    return lastSocket;
  },
}));

const { WebSocketClient: Client } = await import("./websocket-client.svelte");

/** Every client a test builds, destroyed after it so no retry timer it left fires into the next. */
const built: InstanceType<typeof Client>[] = [];
class WebSocketClient extends Client {
  constructor(config: WebSocketConfig) {
    super(config);
    built.push(this);
  }
}

const config: WebSocketConfig = {
  url: "http://tenant.example.test",
  reconnectAttempts: Infinity,
  reconnectDelay: 50,
  maxReconnectDelay: 100,
  pingTimeout: 4000,
  pingInterval: 2000,
};

function stubTicketEndpoint(body: unknown, ok = true) {
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => ({ ok, status: ok ? 200 : 500, json: async () => body }))
  );
}

/**
 * Stub the ticket endpoint so each successive call gets the next body, the last one repeating. A
 * pending promise stands in for a fetch still in flight.
 */
function stubTicketSequence(bodies: PromiseLike<unknown>[]) {
  let call = 0;
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => {
      const body = bodies[Math.min(call++, bodies.length - 1)];
      return { ok: true, status: 200, json: () => body };
    })
  );
}

/** Let queued microtasks run, so a resolved ticket fetch reaches the client. */
const flush = () => new Promise<void>((resolve) => setTimeout(resolve, 0));

afterEach(() => {
  for (const client of built.splice(0)) client.destroy();
  vi.unstubAllGlobals();
  lastSocket = null;
  lastUrl = null;
});

describe("WebSocketClient handshake ticket handling", () => {
  it("is idle before a connection has been attempted", () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });

    expect(new WebSocketClient(config).connectionStatus).toBe("idle");
  });

  it("ignores a superseded ticket fetch that resolves after a good handshake", async () => {
    let releaseStale: (() => void) | undefined;
    const stale = new Promise<unknown>((resolve) => {
      releaseStale = () => resolve({ token: null });
    });
    stubTicketSequence([stale, Promise.resolve({ token: "a-verifiable-ticket" })]);

    const client = new WebSocketClient(config);
    client.connect();
    const socket = lastSocket!;

    // The first attempt's ticket is still in flight when the engine reopens, so
    // a second attempt starts and gets a good ticket.
    void socket.sendHandshake();
    await socket.sendHandshake();

    // The superseded fetch resolves with no ticket while the server's
    // acceptance of the good handshake is still on the wire.
    releaseStale!();
    await flush();
    socket.fireConnect();

    expect(client.connectionStatus).toBe("connected");
    expect(socket.disconnectCalls).toBe(0);
  });

  it("does not let an abandoned socket's denial condemn its replacement", async () => {
    let releaseStale: (() => void) | undefined;
    const stale = new Promise<unknown>((resolve) => {
      // A definitive denial: no ticket and no `retry` flag.
      releaseStale = () => resolve({ token: null });
    });
    stubTicketSequence([stale, Promise.resolve({ token: "a-verifiable-ticket" })]);

    const client = new WebSocketClient(config);
    client.connect();
    const abandoned = lastSocket!;
    void abandoned.sendHandshake();

    // A reconnect replaces the socket while the first ticket is still in
    // flight.
    client.disconnect();
    client.connect();
    const current = lastSocket!;
    await current.sendHandshake();

    releaseStale!();
    await flush();

    // The bridge refuses this handshake for an unrelated reason. A denial
    // carried over from the abandoned socket would report it as a terminal
    // policy refusal instead, silently and with no retry.
    current.handlers.get("connect_error")?.(new Error("tenant_unresolved"));

    expect(client.connectionStatus).toBe("error");
  });

  it("reports connected once a ticket is accepted", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.handshake();

    expect(client.connectionStatus).toBe("connected");
    expect(client.isConnected).toBe(true);
    expect(lastSocket!.disconnectCalls).toBe(0);
  });

  it("drops a ticket-less handshake instead of reporting it connected", async () => {
    stubTicketEndpoint({ token: null, retry: true });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.handshake();

    expect(client.connectionStatus).not.toBe("connected");
    expect(client.isConnected).toBe(false);
    expect(lastSocket!.disconnectCalls).toBe(1);
  });

  it("retries after a transient ticket failure", async () => {
    stubTicketEndpoint({ token: null, retry: true });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.handshake();

    expect(client.connectionStatus).toBe("connecting");
    await vi.waitFor(() => expect(lastSocket!.connectCalls).toBeGreaterThan(0));
  });

  it("reports unauthorized, not an error, when realtime is definitively denied", async () => {
    stubTicketEndpoint({ token: null });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.handshake();

    expect(client.connectionStatus).toBe("unauthorized");
    expect(client.lastError).toBeNull();
    expect(lastSocket!.connectCalls).toBe(0);
  });

  it("reports unauthorized when the bridge rejects a denied connection", async () => {
    stubTicketEndpoint({ token: null });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.rejectHandshake("unauthorized");

    expect(client.connectionStatus).toBe("unauthorized");
    expect(client.lastError).toBeNull();
  });

  it("stops without retrying or notifying when the bridge refuses a share host", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    const onConnectError = vi.fn();
    client.on("connect_error", onConnectError);

    client.connect();
    await lastSocket!.rejectHandshake("share_realtime_unsupported");
    await new Promise<void>((resolve) => setTimeout(resolve, config.maxReconnectDelay * 3));

    expect(client.connectionStatus).toBe("unauthorized");
    expect(client.lastError).toBeNull();
    expect(onConnectError).not.toHaveBeenCalled();
    expect(lastSocket!.connectCalls).toBe(0);
  });

  it("opens no socket and asks for no ticket on a share host", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient({ ...config, shareHost: true });

    client.prefetchTicket();
    client.connect();
    client.ensureConnected();
    await flush();

    expect(lastSocket).toBeNull();
    expect(fetch).not.toHaveBeenCalled();
    expect(client.connectionStatus).toBe("unauthorized");
    expect(client.lastError).toBeNull();
  });

  it("surfaces an error once a ticket outage outlasts the quiet retries", async () => {
    stubTicketEndpoint({ token: null, retry: true });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.handshake();

    expect(client.connectionStatus).toBe("connecting");
    await vi.waitFor(() => expect(client.connectionStatus).toBe("error"), {
      timeout: 5000,
    });
  });

  it("treats an empty token as no ticket, matching the bridge", async () => {
    stubTicketEndpoint({ token: "", retry: true });
    const client = new WebSocketClient(config);

    client.connect();
    await lastSocket!.handshake();

    expect(client.connectionStatus).not.toBe("connected");
    expect(lastSocket!.disconnectCalls).toBeGreaterThan(0);
  });
});

describe("WebSocketClient fresh ticket requests", () => {
  it.each([
    [
      "a fresh ticket",
      { token: "a-fresh-ticket" },
      true,
      { token: "a-fresh-ticket", denied: false },
    ],
    ["a denial once realtime is denied", { token: null }, true, { token: null, denied: true }],
    [
      "no ticket and no denial when the endpoint flags a retry",
      { token: null, retry: true },
      true,
      { token: null, denied: false },
    ],
    ["no ticket and no denial when the endpoint fails", {}, false, { token: null, denied: false }],
  ])("answers the bridge's request with %s", async (_case, body, ok, answered) => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    client.connect();
    const socket = lastSocket!;
    await socket.handshake();

    stubTicketEndpoint(body, ok);
    const ack = vi.fn();
    socket.handlers.get("realtime_ticket")!(ack);
    await flush();

    expect(ack).toHaveBeenCalledWith(answered);
  });
});

describe("WebSocketClient relay_returned", () => {
  it("passes on that the bridge has the API back", () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    const returned = vi.fn();
    client.on("relay_returned", returned);
    client.connect();

    lastSocket!.handlers.get("relay_returned")!();

    expect(returned).toHaveBeenCalledOnce();
  });
});

describe("WebSocketClient.connect with a socket already open", () => {
  it("opens one socket when called twice", () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);

    client.connect();
    const first = lastSocket;
    client.connect();

    expect(lastSocket).toBe(first);
    expect(first!.disconnectCalls).toBe(0);
  });

  it("opens no second socket after ensureConnected opened one", () => {
    // A tab hidden during the first load reconnects through ensureConnected
    // before the store's deferred connect() runs.
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);

    client.ensureConnected();
    const first = lastSocket;
    client.connect();

    expect(first).not.toBeNull();
    expect(lastSocket).toBe(first);
  });
});

describe("WebSocketClient.ensureConnected", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("reopens a socket that dropped", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    client.connect();
    const socket = lastSocket!;
    await socket.handshake();

    socket.connected = false;
    socket.handlers.get("disconnect")?.("transport close");
    client.ensureConnected();

    expect(socket.connectCalls).toBe(1);
  });

  it("leaves a definitively denied session down", async () => {
    stubTicketEndpoint({ token: null });
    const client = new WebSocketClient(config);
    client.connect();
    await lastSocket!.handshake();

    client.ensureConnected();

    expect(lastSocket!.connectCalls).toBe(0);
    expect(client.connectionStatus).toBe("unauthorized");
  });

  it("cancels a pending auth retry instead of racing it", async () => {
    vi.useFakeTimers();
    stubTicketEndpoint({ token: null, retry: true });
    const client = new WebSocketClient(config);
    client.connect();
    const socket = lastSocket!;
    await socket.handshake();

    // Hold the manual attempt's ticket fetch open, so only a leftover retry
    // timer could start another connect.
    vi.stubGlobal(
      "fetch",
      vi.fn(() => new Promise(() => {}))
    );
    client.ensureConnected();
    await vi.advanceTimersByTimeAsync(config.maxReconnectDelay * 2);

    expect(socket.connectCalls).toBe(1);
  });
});

describe("WebSocketClient.prefetchTicket", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  /** Ticket endpoint answering each call with a distinct ticket, failing the calls listed. */
  function stubCountingTickets(failing: number[] = []) {
    let call = 0;
    const fetchTicket = vi.fn(async () => {
      call++;
      const token = failing.includes(call) ? null : `ticket-${call}`;
      return {
        ok: true,
        status: 200,
        json: async () => ({ token, retry: token == null || undefined }),
      };
    });
    vi.stubGlobal("fetch", fetchTicket);
    return fetchTicket;
  }

  /** The token the socket's `auth` callback hands Socket.IO for one attempt. */
  function presentedToken(socket: FakeSocket): Promise<unknown> {
    return new Promise((resolve) =>
      socket.options.auth((data) => resolve((data as { token: string }).token))
    );
  }

  it("requests the ticket once, before connect", () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);

    client.prefetchTicket();
    client.prefetchTicket();

    expect(fetchTicket).toHaveBeenCalledTimes(1);
    expect(lastSocket).toBeNull();
  });

  it("presents the prefetched ticket on the first connect without a second request", async () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.prefetchTicket();

    client.connect();

    expect(await presentedToken(lastSocket!)).toBe("ticket-1");
    expect(fetchTicket).toHaveBeenCalledTimes(1);
  });

  it("fetches a fresh ticket for a reconnect", async () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.prefetchTicket();
    client.connect();
    await presentedToken(lastSocket!);

    expect(await presentedToken(lastSocket!)).toBe("ticket-2");
    expect(fetchTicket).toHaveBeenCalledTimes(2);
  });

  it("fetches a fresh ticket when the prefetch got none", async () => {
    const fetchTicket = stubCountingTickets([1]);
    const client = new WebSocketClient(config);
    client.prefetchTicket();

    client.connect();

    expect(await presentedToken(lastSocket!)).toBe("ticket-2");
    expect(fetchTicket).toHaveBeenCalledTimes(2);
  });

  it("does not request a ticket without a socket URL", () => {
    const fetchTicket = stubCountingTickets();

    new WebSocketClient({ ...config, url: "" }).prefetchTicket();

    expect(fetchTicket).not.toHaveBeenCalled();
  });

  it("does not request a ticket once a socket exists", () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.connect();

    client.prefetchTicket();

    expect(fetchTicket).not.toHaveBeenCalled();
  });

  it("presents the prefetched ticket to only the first of two overlapping attempts", async () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.prefetchTicket();
    client.connect();

    // The superseded first attempt never completes its handshake, so only the
    // request count shows it took the prefetched ticket.
    void presentedToken(lastSocket!);
    const second = await presentedToken(lastSocket!);

    expect(second).toBe("ticket-2");
    expect(fetchTicket).toHaveBeenCalledTimes(2);
  });

  it("discards a prefetched ticket when disconnected", async () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.prefetchTicket();

    client.disconnect();
    client.connect();

    expect(await presentedToken(lastSocket!)).toBe("ticket-2");
    expect(fetchTicket).toHaveBeenCalledTimes(2);
  });

  it("discards a prefetched ticket when destroyed", async () => {
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.prefetchTicket();

    client.destroy();
    client.connect();

    expect(await presentedToken(lastSocket!)).toBe("ticket-2");
    expect(fetchTicket).toHaveBeenCalledTimes(2);
  });

  it("accepts a prefetched definitive denial without asking again", async () => {
    stubTicketEndpoint({ token: null });
    const client = new WebSocketClient(config);
    client.prefetchTicket();

    client.connect();
    await lastSocket!.handshake();

    expect(fetch).toHaveBeenCalledTimes(1);
    expect(client.connectionStatus).toBe("unauthorized");
  });

  it("does not present a prefetched ticket that may be near its expiry", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    const fetchTicket = stubCountingTickets();
    const client = new WebSocketClient(config);
    client.prefetchTicket();

    vi.setSystemTime(Date.now() + 61_000);
    client.connect();

    expect(await presentedToken(lastSocket!)).toBe("ticket-2");
    expect(fetchTicket).toHaveBeenCalledTimes(2);
  });
});

describe("WebSocketClient refused by the bridge for a passing fault", () => {
  afterEach(() => vi.useRealTimers());

  it("tries again after a growing, capped delay, and tells of the fault once until it connects", async () => {
    vi.useFakeTimers();
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient({ ...config, reconnectDelay: 100, maxReconnectDelay: 300 });
    const told = vi.fn();
    client.on("connect_error", told);
    client.connect();
    const socket = lastSocket!;
    const reconnect = vi.spyOn(socket, "connect").mockReturnValue(socket);

    for (const [attempts, delay] of [100, 200, 300, 300].entries()) {
      await socket.rejectHandshake("authorization_error");
      await vi.advanceTimersByTimeAsync(delay - 1);
      expect(reconnect).toHaveBeenCalledTimes(attempts);
      await vi.advanceTimersByTimeAsync(1);
      expect(reconnect).toHaveBeenCalledTimes(attempts + 1);
    }
    expect(told).toHaveBeenCalledOnce();

    await socket.handshake();
    await socket.rejectHandshake("authorization_error");
    expect(told).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(100);
    expect(reconnect).toHaveBeenCalledTimes(5);
  });
});

describe("WebSocketClient without a network", () => {
  it("shows an unreachable bridge as a fault and not as a denial, at load and after a drop", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    const told = vi.fn();
    client.on("connect_error", told);
    client.connect();

    lastSocket!.handlers.get("connect_error")?.(new Error("websocket error"));
    expect(client.connectionStatus).toBe("error");
    expect(told).toHaveBeenCalledOnce();

    await lastSocket!.handshake();
    expect(client.connectionStatus).toBe("connected");
    lastSocket!.handlers.get("disconnect")?.("transport close");
    expect(client.connectionStatus).toBe("disconnected");
    lastSocket!.handlers.get("connect_error")?.(new Error("websocket error"));
    expect(client.connectionStatus).toBe("error");
  });

  it("tries again when its ticket request fails", async () => {
    vi.stubGlobal("fetch", vi.fn().mockRejectedValueOnce(new TypeError("Failed to fetch")));
    const client = new WebSocketClient(config);
    client.connect();
    await lastSocket!.handshake();
    expect(client.connectionStatus).toBe("connecting");

    stubTicketEndpoint({ token: "a-verifiable-ticket" });

    await vi.waitFor(() => expect(client.connectionStatus).toBe("connected"));
  });
});

describe("WebSocketClient tracker updates", () => {
  /** A client past the handshake, so its event listeners are live. */
  async function connectedClient(): Promise<InstanceType<typeof WebSocketClient>> {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    client.connect();
    await lastSocket!.handshake();
    return client;
  }

  const trackerUpdate = {
    action: "create",
    instance: { id: "tracker-1", definitionName: "Sensor" },
  };

  it("dispatches a trackerUpdate to the registered handler", async () => {
    const client = await connectedClient();
    const handler = vi.fn();
    client.on("trackerUpdate", handler);

    lastSocket!.handlers.get("trackerUpdate")?.(trackerUpdate);

    expect(handler).toHaveBeenCalledWith(trackerUpdate);
  });

  it("drops a trackerUpdate carrying an unknown action", async () => {
    const client = await connectedClient();
    const handler = vi.fn();
    client.on("trackerUpdate", handler);

    lastSocket!.handlers.get("trackerUpdate")?.({
      action: "explode",
      instance: { id: "tracker-1" },
    });

    expect(handler).not.toHaveBeenCalled();
  });

  it("drops a trackerUpdate whose instance has no id", async () => {
    const client = await connectedClient();
    const handler = vi.fn();
    client.on("trackerUpdate", handler);

    lastSocket!.handlers.get("trackerUpdate")?.({
      action: "ack",
      instance: { definitionName: "Sensor" },
    });

    expect(handler).not.toHaveBeenCalled();
  });
});

describe("WebSocketClient notification archives", () => {
  it("hands the notification inside the server's archive payload to the handler", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });
    const client = new WebSocketClient(config);
    client.connect();
    await lastSocket!.handshake();
    const handler = vi.fn();
    client.on("notificationArchived", handler);
    const notification = {
      id: "n1",
      title: "Urgent low",
      shownInBell: true,
      raisedOnDevice: false,
    };

    lastSocket!.handlers.get("notificationArchived")?.({
      notification,
      archiveReason: "Expired",
    });

    expect(handler).toHaveBeenCalledWith(notification);
  });
});

describe("WebSocketClient on another bridge namespace", () => {
  const overviewConfig: WebSocketConfig = {
    ...config,
    url: "http://example.test",
    namespace: "/overview",
    ticketPath: "/realtime/overview-ticket",
  };

  it("joins the tenant namespace with a ticket from /realtime/ticket when it names neither", async () => {
    stubTicketEndpoint({ token: "a-verifiable-ticket" });

    new WebSocketClient(config).connect();
    await lastSocket!.handshake();

    expect(lastUrl).toBe("http://tenant.example.test");
    expect(vi.mocked(fetch).mock.calls[0][0]).toBe("http://tenant.example.test/realtime/ticket");
  });

  it("joins its namespace with a ticket from its own ticket path", async () => {
    stubTicketEndpoint({ token: "an-overview-ticket" });
    const client = new WebSocketClient(overviewConfig);

    await client.connectIfAdmitted();
    await lastSocket!.handshake();

    expect(lastUrl).toBe("http://example.test/overview");
    expect(vi.mocked(fetch).mock.calls.map(([url]) => url)).toEqual([
      "http://example.test/realtime/overview-ticket",
    ]);
    expect(client.connectionStatus).toBe("connected");
  });

  it("opens no socket for a denied viewer, and does not ask again", async () => {
    stubTicketEndpoint({ token: null });
    const client = new WebSocketClient(overviewConfig);

    await client.connectIfAdmitted();
    await new Promise((resolve) => setTimeout(resolve, overviewConfig.maxReconnectDelay * 2));

    expect(lastSocket).toBeNull();
    expect(client.connectionStatus).toBe("unauthorized");
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it("opens the socket after a transient ticket failure, so its handshake retries", async () => {
    stubTicketEndpoint({ token: null, retry: true });
    const client = new WebSocketClient(overviewConfig);

    await client.connectIfAdmitted();

    expect(lastSocket).not.toBeNull();
  });

  it("opens no socket when it is closed while its ticket is in flight", async () => {
    let release: (() => void) | undefined;
    stubTicketSequence([new Promise((resolve) => (release = () => resolve({ token: "late" })))]);
    const client = new WebSocketClient(overviewConfig);

    const admitted = client.connectIfAdmitted();
    client.disconnect();
    release!();
    await admitted;

    expect(lastSocket).toBeNull();
  });

  it("hands an overview ping to its handler", async () => {
    stubTicketEndpoint({ token: "an-overview-ticket" });
    const client = new WebSocketClient(overviewConfig);
    const handler = vi.fn();
    client.on("overviewUpdate", handler);
    await client.connectIfAdmitted();
    await lastSocket!.handshake();

    lastSocket!.handlers.get("overviewUpdate")?.({
      tenantId: "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1b",
    });

    expect(handler).toHaveBeenCalledOnce();
  });
});
